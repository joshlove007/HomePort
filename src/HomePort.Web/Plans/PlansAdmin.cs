using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate.Proxy;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plans;

/// <summary>
/// The one place plans are made, cancelled, rejected and applied (docs/admin-api.md "Plans"). A token (or a person
/// through the API) makes one; HomePort runs its steps in a transaction it throws away, to check them with the direct
/// endpoints' own rules, owners and risk, and keeps each step's precondition. Only an Admin on the approval page
/// (<see cref="AdminCall.MayApprove"/>) applies it, all or nothing, as themselves, once.
/// </summary>
internal static class PlansAdmin
{
    public const int MaxSteps = 50;
    public const int NoteLimit = 1000;
    public const int ClientRefLimit = 100;

    /// <summary>The refusal's data when the maker already has a plan with that <c>clientRef</c>: that plan's id.</summary>
    internal sealed record ClientRefTaken(string PlanId);
    public const int ReasonLimit = 500;

    /// <summary>How long a plan waits for an Admin before it can't be approved any more.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Stale = "stale";
    public const string Rejected = "rejected";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";

    public const string ApprovalPath = "/admin/plans";

    /// <summary>A refusal for one step of a plan being made: which step, and why.</summary>
    internal sealed record StepRefusal(int Step, AdminError Error);

    /// <summary>Makes a plan from <paramref name="request"/>, or says which step can't be planned and why.</summary>
    public static async Task<(AgentPlan? Plan, AdminError? Error, int? Step)> CreateAsync(AdminCall call, PlanRequest request, CancellationToken cancellationToken)
    {
        if (Check(call, request) is { } invalid)
        {
            return (null, invalid.Error, invalid.Step == 0 ? null : invalid.Step);
        }

        var db = call.Db;
        var clientRef = request.ClientRef?.Trim();
        if (await ClientRefTakenAsync(call, clientRef, cancellationToken) is { } taken)
        {
            return (null, taken, null);
        }

        var drafts = request.Steps!.Select(s => new PlanStep(s.Op!, s.Id, s.Category?.Trim(), s.Body, string.Empty, nameof(AdminRisk.Normal), [])).ToList();
        List<StepResult> results;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
        {
            try
            {
                results = await PlanRunner.RunAsync(call, drafts, PlanRunner.Mode.Make, [.. request.Steps!.Select(s => s.IfMatch?.Trim())], cancellationToken);
            }
            finally
            {
                await transaction.RollbackAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
            }
        }

        if (results.FirstOrDefault(r => r.Error is not null) is { } refused)
        {
            return (null, refused.Error, refused.Number);
        }

        List<PlanStep> steps =
        [
            .. results.Select(r => r.Step with
            {
                Precondition = r.Now,
                Outcome = r.Outcome,
                Risk = r.HighRisks.Count > 0 ? nameof(AdminRisk.High) : nameof(AdminRisk.Normal),
                Reasons = r.HighRisks,
                Warnings = r.Address?.Warnings is { Count: > 0 } warnings ? warnings : null,
            }),
        ];
        var document = new PlanDocument(PlanDocument.CurrentFormat, call.OwnerScope is { } owner ? ItemOwners.Name(owner) : null,
            string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(), steps);
        var operations = document.Serialize();
        var riskiest = steps.Any(s => s.Risk == nameof(AdminRisk.High)) ? AdminRisk.High : AdminRisk.Normal;
        var plan = PlanRules.New(call, NewId(), PlanDocument.Hash(operations), riskiest, Lifetime);
        plan.Operations = operations;
        plan.Text = Text(steps);
        plan.ClientRef = clientRef;
        plan.SharedOwner = await SharedOwnerAsync(call, cancellationToken);
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            // Checked again where it's saved: a second plan with the same clientRef may have been made meanwhile.
            if (await ClientRefTakenAsync(call, clientRef, cancellationToken) is { } takenMeanwhile)
            {
                return takenMeanwhile;
            }

            db.AgentPlans.Add(plan);
            AdminAudit.Add(call, "plan.create", string.Create(CultureInfo.InvariantCulture,
                $"Plan {plan.Id}: {steps.Count} step(s), {plan.Risk} risk{(plan.PlanOnly ? ", plan-only token" : string.Empty)}"));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return (error is null ? plan : null, error, null);
    }

    /// <summary>The checks that need no data: steps, ops, ids, bodies, the note, and the scopes gate steps need.</summary>
    private static StepRefusal? Check(AdminCall call, PlanRequest request)
    {
        if (request.Steps is not { Count: > 0 and <= MaxSteps } steps)
        {
            return new(0, Invalid($"A plan has 1 to {MaxSteps} steps."));
        }

        if (request.Note?.Length > NoteLimit)
        {
            return new(0, Invalid($"note is at most {NoteLimit} characters."));
        }

        if (request.ClientRef?.Trim() is { } clientRef && (clientRef.Length is 0 or > ClientRefLimit || !AdminCall.IsPrintable(clientRef)))
        {
            return new(0, Invalid($"clientRef is 1 to {ClientRefLimit} printable characters."));
        }

        foreach (var (step, number) in steps.Select((step, index) => (step, index + 1)))
        {
            if (step?.Op is not { } op)
            {
                return new(number, Invalid("Each step is an object with an op."));
            }

            string? problem = step switch
            {
                _ when !PlanOps.All.Contains(op) => $"op is one of {string.Join(", ", PlanOps.All)}.",
                _ when PlanOps.HasId(op) != (step.Id is not null) => PlanOps.HasId(op) ? $"{op} needs the item's id." : $"{op} takes no id.",
                // A delete takes no body at all: not an empty object, a list or a value it would quietly ignore.
                _ when (PlanOps.HasBody(op) ? step.Body is not { ValueKind: JsonValueKind.Object } : step.Body is { ValueKind: not JsonValueKind.Null }) =>
                    PlanOps.HasBody(op) ? $"{op} needs a body object." : $"{op} takes no body.",
                _ when step.Category is not null && op is not (PlanOps.TabCreate or PlanOps.TabUpdate) => "Only tab steps take a category by name.",
                _ when step.IfMatch?.Length > 200 => "ifMatch is an ETag, as the item's GET answered it.",
                _ => null,
            };
            if (problem is not null)
            {
                return new(number, Invalid(problem));
            }

            // Who owns what a plan adds is the token's to say, never a step's (Rigging's token: rigging). Its own id for an
            // item (ownerRef) a step may set, but only for a token limited to one owner; the steps' own checks do the rest.
            if (step.Body is { } body && Has(body, "owner"))
            {
                return new(number, new AdminError(StatusCodes.Status422UnprocessableEntity,
                    "A plan's steps can't set owner: what a plan adds belongs to the token that made it.", Code: "plan.owner-not-settable"));
            }

            if (step.Body is { } withRef && Has(withRef, "ownerRef") && call.OwnerScope is null)
            {
                return new(number, new AdminError(StatusCodes.Status422UnprocessableEntity,
                    "Only a token limited to one owner (a service such as Rigging) sets ownerRef, its own id for an item.", Code: "plan.owner-ref-needs-owner"));
            }

            if (PlanOps.IsGate(op) && !call.Allows(AgentScopes.GateWrite))
            {
                return new(number, new AdminError(StatusCodes.Status403Forbidden, $"{op} needs a token with {AgentScopes.GateWrite}.", Code: "auth.scope"));
            }

            if (PlanOps.IsGate(op) && !call.Caller.Meets(GroupLevels.Admin))
            {
                return new(number, new AdminError(StatusCodes.Status403Forbidden, "Only Admins change the gate.", Code: "auth.forbidden"));
            }

            if (op == PlanOps.AddressUpdate && CheckAddress(call, steps.Count) is { } notThis)
            {
                return new(number, notThis);
            }
        }

        return null;
    }

    // Before anything is worked out: what HomePort says about the step (warnings, errors) tells what's set now, so it needs the
    // right to read that.
    private static AdminError? CheckAddress(AdminCall call, int steps) =>
        call.MayChange(ItemOwner.HomePort) ??
        (!call.Caller.Meets(GroupLevels.Admin)
            ? new AdminError(StatusCodes.Status403Forbidden, "Only Admins change HomePort's address and network settings.", Code: "auth.forbidden")
        : !call.Allows(AgentScopes.Read)
            ? new AdminError(StatusCodes.Status403Forbidden, $"{PlanOps.AddressUpdate} needs a token with {AgentScopes.Read}.", Code: "auth.scope")
        : steps > 1
            ? new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"{PlanOps.AddressUpdate} goes in a plan of its own. It undoes itself unless an Admin keeps it, and the other steps would stay.", Code: "plan.address-alone")
        : null);

    /// <summary>Whether a plan changes HomePort's address settings, which is approved on its page only: HomePort checks the approver's own device there.</summary>
    public static bool IsAddressChange(PlanDocument? document) => document?.Steps.Any(step => step.Op == PlanOps.AddressUpdate) == true;

    public static readonly AdminError AddressOnPage = new(StatusCodes.Status403Forbidden,
        "Approve this plan on its page: HomePort checks there that it doesn't trust your own device, and you need a browser to keep the change.", Code: "plan.page-only");

    /// <summary>Whether <paramref name="body"/>, at any depth (an import's apps too), has a field called <paramref name="name"/> (any case).</summary>
    private static bool Has(JsonElement body, string name) => body.ValueKind switch
    {
        JsonValueKind.Object => body.EnumerateObject().Any(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || Has(field.Value, name)),
        JsonValueKind.Array => body.EnumerateArray().Any(item => Has(item, name)),
        _ => false,
    };

    /// <summary>The refusal when the maker (<see cref="SameMakerAsync"/>) already has a plan with <paramref name="clientRef"/>.</summary>
    private static async Task<AdminError?> ClientRefTakenAsync(AdminCall call, string? clientRef, CancellationToken cancellationToken)
    {
        if (clientRef is null)
        {
            return null;
        }

        var existing = await (await SameMakerAsync(call, cancellationToken)).AsNoTracking()
            .Where(p => p.ClientRef == clientRef)
            .Select(p => p.Id).FirstOrDefaultAsync(cancellationToken);
        return existing is null
            ? null
            : new AdminError(StatusCodes.Status409Conflict, "You already have a plan with this clientRef; its id is in planId.", new ClientRefTaken(existing),
                "plan.client-ref-exists");
    }

    /// <summary>
    /// The plans made by the same maker as <paramref name="call"/>: its token's, or the person's made without one. Rigging's
    /// tokens (owner <c>rigging</c>, not agent tokens) share theirs, revoked and expired ones' too, so a replacement token
    /// finds its predecessor's plans. Every other token keeps its own, <c>external</c> ones too: unrelated tools may share
    /// that owner.
    /// </summary>
    public static async Task<IQueryable<AgentPlan>> SameMakerAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var db = call.Db;
        if (call.Via.TokenId is not { } tokenId)
        {
            var userId = call.Caller.Id;
            return db.AgentPlans.Where(p => p.CreatedByTokenId == null && p.CreatedByUserId == userId);
        }

        return await SharedOwnerAsync(call, cancellationToken) is { } shared
            // Its own too: a plan made before sharing whose clientRef another of Rigging's plans already had stays unshared.
            ? db.AgentPlans.Where(p => p.SharedOwner == shared || p.CreatedByTokenId == tokenId)
            : db.AgentPlans.Where(p => p.CreatedByTokenId == tokenId);
    }

    /// <summary>The owner whose tokens share the calling token's plans (<see cref="AgentPlan.SharedOwner"/>), or null.</summary>
    private static async Task<string?> SharedOwnerAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var rigging = ItemOwners.Name(ItemOwner.Rigging);
        return call.Via.TokenId is { } tokenId &&
            await call.Db.ApiTokens.AnyAsync(t => t.Id == tokenId && t.OwnerScope == rigging && t.Kind != ApiToken.KindAgent, cancellationToken)
            ? rigging
            : null;
    }

    /// <summary>The plans <paramref name="call"/> may read: an Admin's session, everyone's; a token, its maker's (<see cref="SameMakerAsync"/>).</summary>
    public static async Task<IQueryable<AgentPlan>> VisibleAsync(AdminCall call, CancellationToken cancellationToken) =>
        call.Via.TokenId is null ? call.Db.AgentPlans.AsNoTracking() : (await SameMakerAsync(call, cancellationToken)).AsNoTracking();

    /// <summary>The plan, or null.</summary>
    public static async Task<AgentPlan?> FindAsync(HomePortDb db, string id, CancellationToken cancellationToken) =>
        await db.AgentPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken);

    /// <summary>Its status as it is now: a pending plan past its expiry is <c>expired</c>.</summary>
    public static string StatusOf(AgentPlan plan, DateTime now) => plan.Status == Pending && now >= plan.Expires ? Expired : plan.Status;

    /// <summary>Plans waiting for an Admin, for the admin menu and the Overview.</summary>
    public static Task<int> CountPendingAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken) =>
        db.AgentPlans.CountAsync(p => p.Status == Pending && p.Expires > now, cancellationToken);

    /// <summary>The token that made a plan as the approval page shows it; null when a person made it.</summary>
    /// <param name="OwnerScope">The only owner whose items the token changes, and whose its plans' new items are (<c>rigging</c>).</param>
    internal sealed record Maker(int Id, string Name, string Owner, string Kind, IReadOnlyList<string> Scopes, DateTime Expires, DateTime? Revoked, string? OwnerScope);

    public static async Task<Maker?> MakerAsync(HomePortDb db, AgentPlan plan, CancellationToken cancellationToken) =>
        plan.CreatedByTokenId is { } tokenId &&
        await db.ApiTokens.AsNoTracking().Where(t => t.Id == tokenId)
            .Select(t => new { t.Id, t.Name, Owner = t.User!.Username, t.Kind, t.Scopes, t.Expires, t.Revoked, t.OwnerScope })
            .FirstOrDefaultAsync(cancellationToken) is { } t
            ? new Maker(t.Id, t.Name, t.Owner, t.Kind, ApiTokens.ApiTokenScopes.Parse(t.Scopes).Order(StringComparer.Ordinal).ToList(), t.Expires, t.Revoked, t.OwnerScope)
            : null;

    /// <summary>The maker (<see cref="SameMakerAsync"/>: for Rigging, any of its tokens) withdraws its own pending plan.</summary>
    public static async Task<AdminError?> CancelAsync(AdminCall call, string id, CancellationToken cancellationToken)
    {
        var db = call.Db;
        return await AdminWrite.RunAsync(db, async () =>
        {
            var plan = await (await SameMakerAsync(call, cancellationToken)).FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
            if (plan is null)
            {
                return NotFound;
            }

            if (StatusOf(plan, call.Now) != Pending)
            {
                return NotPending(plan, call.Now);
            }

            (plan.Status, plan.Reason) = (Cancelled, plan.CreatedByTokenId == call.Via.TokenId
                ? "Cancelled by the token that made it."
                : $"Cancelled by another token of the same owner: {call.Via.TokenName}.");
            AdminAudit.Add(call, "plan.cancel", $"Plan {plan.Id}");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// What the plan would do if it were applied now, worked out from the live data in a transaction that is thrown
    /// away, as the Admin looking at it: each step's real before and after, whether its precondition still holds, and the
    /// risk HomePort finds now.
    /// </summary>
    public static async Task<List<StepResult>> PreviewAsync(AdminCall call, AgentPlan plan, CancellationToken cancellationToken)
    {
        if (PlanDocument.Parse(plan.Operations) is not { } document)
        {
            return [];
        }

        var db = call.Db;
        var maker = await MakerAsync(db, plan, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            return await PlanRunner.RunAsync(ApplyCall(call, plan, maker), document.Steps, PlanRunner.Mode.Preview, null, cancellationToken);
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>What <see cref="ApproveAsync"/> did: the message for the Admin, and whether anything was applied.</summary>
    internal sealed record Outcome(bool Applied, string Message, AdminError? Error)
    {
        /// <summary>A step changed the gate (or a tab's app address), so it reloads after the commit.</summary>
        public bool ReloadsGate { get; init; }

        /// <summary>New address settings are being tried now: they're kept or undone on Address and network.</summary>
        public bool TriesAddress { get; init; }
    }

    /// <summary>
    /// Approves and applies the plan in one transaction, as the Admin of <paramref name="call"/> (re-read first), only
    /// when it's the plan they were shown (<paramref name="shownHash"/>, checked against HomePort's own hash of the stored
    /// steps), still pending, and every step's precondition still holds. A High-risk plan also needs them to confirm it's
    /// them (<see cref="FreshCode"/>), and so does one with a step that asks on its own page (<see cref="StepResult.Asks"/>).
    /// Any refusal applies nothing. A plan applies once: a second approval (another tab, a double click) changes nothing and says so.
    /// </summary>
    public static async Task<Outcome> ApproveAsync(AdminCall call, string id, string shownHash, string? code, CancellationToken cancellationToken)
    {
        var db = call.Db;
        Outcome? done = null;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var (approver, refusal) = await MayDecideAsync(call, cancellationToken);
            var plan = await db.AgentPlans.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
            if (approver is null || plan is null)
            {
                return refusal ?? NotFound;
            }

            call = call with { Caller = approver };

            if (plan.Status == Applied)
            {
                done = new Outcome(false, "This plan was already applied, so nothing was done again.", null);
                return null;
            }

            if (StatusOf(plan, call.Now) != Pending)
            {
                return NotPending(plan, call.Now);
            }

            if (PlanDocument.Hash(plan.Operations ?? string.Empty) != plan.Hash || !string.Equals(plan.Hash, shownHash, StringComparison.Ordinal) ||
                PlanDocument.Parse(plan.Operations) is not { } document)
            {
                return new AdminError(StatusCodes.Status409Conflict, "This isn't the plan the page showed. Reload the page and check it again.", Code: "plan.changed");
            }

            var address = IsAddressChange(document);
            if (address && (call.Via.Kind != AdminVia.Ui || call.RequestHost is null))
            {
                return AddressOnPage;
            }

            // A token revoked since (lost, or misbehaving), or revoked and cleared away: nothing it asked for applies.
            var maker = await MakerAsync(db, plan, cancellationToken);
            if (maker?.Revoked is not null || (plan.CreatedByTokenId is not null && maker is null))
            {
                return new AdminError(StatusCodes.Status409Conflict, "The token that made this plan was revoked, so the plan can't be approved.", Code: "plan.token-revoked");
            }

            // The steps run limited to the token's owner, as when the plan was made; the plan says which that was.
            if (ItemOwners.Parse(maker?.OwnerScope) != ItemOwners.Parse(document.Owner))
            {
                return new AdminError(StatusCodes.Status409Conflict, "This plan's owner doesn't match the token that made it.", Code: "plan.changed");
            }

            var high = plan.Risk == nameof(AdminRisk.High);
            var results = await PlanRunner.RunAsync(ApplyCall(call, plan, maker), document.Steps, PlanRunner.Mode.Apply, null, cancellationToken);
            if (results.FirstOrDefault(r => r.Error is not null) is { } failed)
            {
                return StepError(failed);
            }

            // Riskier now than when it was made (a setting it depends on changed): the Admin approved it as Normal.
            if (!high && results.FirstOrDefault(r => r.HighRisks.Count > 0) is { } riskier)
            {
                return StepError(riskier with { Error = PlanRunner.ChangedSince });
            }

            // After the steps, rolled back when it's refused: only they show what the plan opens from what's saved now. When that
            // changes before the answer, a step finds or leaves something else than the plan says, and it's refused above.
            var why = GateLoosened.All([.. results.SelectMany(r => r.Loosens)]);
            ConfirmChoice? covers = null;
            if (high)
            {
                (var wrongCode, covers) = await CheckCodeAsync(call, code, cancellationToken);
                if (wrongCode is not null)
                {
                    wrongCode.Ask?.Why = why;
                    return wrongCode;
                }
            }

            // Whoever approves makes the change, so it asks them what it would ask on its own page. Confirmed just now for the
            // risk covers that too, and a code works once; otherwise the code wasn't needed yet.
            if (call.Via.Kind == AdminVia.Ui)
            {
                if (covers != ConfirmChoice.EveryTime && results.SelectMany(r => r.Asks).ToList() is { Count: > 0 } groups &&
                    await SignInProof.RequireAndKeepAsync(call, (await StepUp.SettingsAsync(call.Services, cancellationToken)).Strictest(groups), code,
                        SignInProof.SettingsPurpose, cancellationToken, address ? ConfirmNeed.SecondStep : ConfirmNeed.Any) is { } unconfirmed)
                {
                    unconfirmed.Ask?.Why = why;
                    return unconfirmed;
                }

                SignInProof.UsedUp(call.Services, call.Caller);
            }

            db.ChangeTracker.Clear();
            var claimed = await db.AgentPlans.Where(p => p.Id == id && p.Status == Pending).ExecuteUpdateAsync(p => p
                .SetProperty(x => x.Status, Applied)
                .SetProperty(x => x.Applied, call.Now)
                .SetProperty(x => x.Approved, call.Now)
                .SetProperty(x => x.ApprovedByUserId, call.Caller.Id), cancellationToken);
            if (claimed != 1)
            {
                return new AdminError(StatusCodes.Status409Conflict, "This plan was already applied, so nothing was done again.", Code: "plan.applied");
            }

            if (call.Via.Kind == AdminVia.Cli && results.Any(r => r.ReloadsGate))
            {
                await GateConfig.PublishAsync(call.Services, cancellationToken);
            }

            AdminAudit.Add(ApplyCall(call, plan, maker), "plan.apply", string.Create(CultureInfo.InvariantCulture,
                $"Plan {plan.Id}: {results.Count} step(s) applied, {plan.Risk} risk; approved by {call.Caller.Username}"));
            await db.SaveChangesAsync(cancellationToken);
            var tries = address && (await call.Services.GetRequiredService<Address.AddressChanges>().ReadAsync(db, cancellationToken)).Settings.Pending is not null;
            done = new Outcome(true, tries ? "HomePort uses the new settings now. Keep them, or it goes back in two minutes." : results.Count == 1 ? "Applied the plan's change." : $"Applied the plan's {results.Count} changes.", null)
            {
                ReloadsGate = results.Any(r => r.ReloadsGate),
                TriesAddress = tries,
            };
            return null;
        }, cancellationToken);

        if (error is null)
        {
            if (done!.TriesAddress)
            {
                await call.Services.GetRequiredService<Address.AddressChanges>().RefreshAsync(CancellationToken.None);
            }

            if (done!.ReloadsGate)
            {
                // Committed: the gate must follow even if the page has gone.
                await GateApiEndpoints.ReloadAsync(call);
            }

            return done;
        }

        // Steps that no longer fit make the plan stale: the agent makes it again from what's there now.
        if (error.Code is "plan.stale" or "plan.step-refused")
        {
            db.ChangeTracker.Clear();
            await db.AgentPlans.Where(p => p.Id == id && p.Status == Pending)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.Status, Stale).SetProperty(x => x.Reason, Shorten(error.Message)), CancellationToken.None);
        }

        return new Outcome(false, error.Message, error);
    }

    /// <summary>An Admin turns the plan down, with an optional reason the agent reads.</summary>
    public static async Task<AdminError?> RejectAsync(AdminCall call, string id, string? reason, CancellationToken cancellationToken)
    {
        var db = call.Db;
        return await AdminWrite.RunAsync(db, async () =>
        {
            var (rejecter, refusal) = await MayDecideAsync(call, cancellationToken);
            var plan = await db.AgentPlans.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
            if (rejecter is null || plan is null)
            {
                return refusal ?? NotFound;
            }

            if (StatusOf(plan, call.Now) != Pending)
            {
                return NotPending(plan, call.Now);
            }

            call = call with { Caller = rejecter };
            (plan.Status, plan.Reason) = (Rejected, string.IsNullOrWhiteSpace(reason) ? "Rejected by an Admin." : Shorten(reason.Trim()));
            AdminAudit.Add(call, "plan.reject", $"Plan {plan.Id}");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// The call the steps run with when applied (and previewed): the approving Admin, through <c>plan:&lt;id&gt;</c> with the
    /// token's name for the audit log, but within the token's limits, as when the plan was made: marked as acting for a
    /// token (rules that let only a person do something still refuse it), and limited to the token's owner
    /// (<see cref="AdminCall.MayChange"/> on every edit and delete; <see cref="AdminCall.OwnerForNew"/> for what it adds).
    /// A person's plan runs as that Admin, with no limit.
    /// </summary>
    private static AdminCall ApplyCall(AdminCall approver, AgentPlan plan, Maker? maker) =>
        new(approver.Services, approver.Caller with { IsScopedToken = plan.CreatedByTokenId is not null },
            new AdminVia(AdminVia.Plan, TokenName: maker?.Name, PlanId: plan.Id))
        {
            OwnerScope = ItemOwners.Parse(maker?.OwnerScope),
            RequestHost = approver.RequestHost,
        };

    /// <summary>
    /// Approving and rejecting: an Admin on an admin page (or the server's <c>admin</c> command), as they are now (their
    /// session still active, still an Admin); else the refusal.
    /// </summary>
    private static async Task<(CurrentUser? Caller, AdminError? Refusal)> MayDecideAsync(AdminCall call, CancellationToken cancellationToken)
    {
        if (!call.MayApprove)
        {
            return (null, new AdminError(StatusCodes.Status403Forbidden, "Only an Admin signed in to HomePort approves or rejects a plan, never a token.", Code: "plan.approver"));
        }

        if (call.Via.Kind == AdminVia.Cli)
        {
            if (call.Caller.Id is not { } id)
            {
                return (call.Caller, null);
            }

            var user = await call.Db.Users.FirstOrDefaultAsync(u => u.Id == id && u.GroupId == GroupLevels.Admin && !u.Locked && !u.Disabled, cancellationToken);
            return user is null
                ? (null, new AdminError(StatusCodes.Status403Forbidden, "That account is no longer an Admin who can sign in.", Code: "plan.approver"))
                : (new CurrentUser(user.Id, user.Username, user.GroupId, null), null);
        }

        return await AdminPage.ResolveCallerAsync(call.Db, call.Caller, call.Now, cancellationToken) is { GroupId: GroupLevels.Admin } current
            ? (current, null)
            : (null, AdminError.NotAuthorized);
    }

    private static async Task<(AdminError? Refused, ConfirmChoice? Covers)> CheckCodeAsync(AdminCall call, string? code, CancellationToken cancellationToken)
    {
        if (call.Via.Kind == AdminVia.Ui)
        {
            var (refused, covers) = await SignInProof.PassAndKeepAsync(call, ConfirmGroup.Plans, code, "plan-approve-code", ConfirmNeed.SecondStep, cancellationToken);
            return (refused.Named("plan."), covers);
        }

        return (await CheckCommandLineCodeAsync(call, code, cancellationToken), null);
    }

    private static async Task<AdminError?> CheckCommandLineCodeAsync(AdminCall call, string? code, CancellationToken cancellationToken)
    {
        // The command line has no session to remember anything in, so it takes a code each time, unless nothing asks for one.
        var settings = await StepUp.SettingsAsync(call.Services, cancellationToken);
        if (!settings.Required || settings.ChoiceFor(ConfirmGroup.Plans) == ConfirmChoice.Never)
        {
            return null;
        }

        if (call.Caller.Id is not { } userId || await call.Db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken) is not { } user)
        {
            return new AdminError(StatusCodes.Status403Forbidden, "A High-risk plan is approved by an Admin who confirms it's them.", Code: "plan.needs-2fa");
        }

        return await FreshCode.CheckCodeAsync(call, user, code, "plan-approve-code", cancellationToken) switch
        {
            FreshCodeResult.Ok => null,
            FreshCodeResult.Limited => new AdminError(StatusCodes.Status429TooManyRequests, "Too many wrong codes. Wait a few minutes and try again.", Code: "plan.code-limit"),
            FreshCodeResult.Wrong => new AdminError(StatusCodes.Status422UnprocessableEntity, "That code didn't work. Use the current code from your authenticator app.", Code: "plan.code"),
            FreshCodeResult.Used => new AdminError(StatusCodes.Status422UnprocessableEntity, FreshCode.UsedMessage, Code: "plan.code"),
            _ => new AdminError(StatusCodes.Status409Conflict, FreshCode.NothingToConfirmWith, Code: "plan.needs-2fa"),
        };
    }

    private static AdminError StepError(StepResult result)
    {
        var error = result.Error!;
        // Somebody is trying other address settings: this plan can wait for that.
        if (error.Code == "address.pending")
        {
            return error;
        }

        return error.Code == "plan.stale"
            ? error with { Message = $"Nothing was applied: step {result.Number} ({result.Step.Op}) was changed since the plan was made." }
            : new AdminError(error.Status, $"Nothing was applied: step {result.Number} ({result.Step.Op}) was refused. {error.Message}", Code: "plan.step-refused");
    }

    private static AdminError NotPending(AgentPlan plan, DateTime now) => StatusOf(plan, now) switch
    {
        Applied => new(StatusCodes.Status409Conflict, "This plan was already applied.", Code: "plan.applied"),
        Expired => new(StatusCodes.Status409Conflict, "This plan expired. The agent has to make it again.", Code: "plan.expired"),
        var status => new(StatusCodes.Status409Conflict, $"This plan is {status}; only a pending plan can be approved, rejected or cancelled.", Code: "plan.not-pending"),
    };

    private static readonly AdminError NotFound = new(StatusCodes.Status404NotFound, "There's no such plan.", Code: "plan.not-found");

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message, Code: "validation");

    private static string Shorten(string text) => text.Length > ReasonLimit ? text[..ReasonLimit] : text;

    /// <summary><c>pl_</c> and 12 random letters and digits (no look-alikes).</summary>
    private static string NewId() => "pl_" + RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 12);

    /// <summary>The plan in a few lines, for <see cref="AgentPlan.Text"/>: ops, ids and risks, never a value from a body.</summary>
    private static string Text(IReadOnlyList<PlanStep> steps)
    {
        var text = new StringBuilder();
        foreach (var (step, number) in steps.Select((step, index) => (step, index + 1)))
        {
            text.Append(CultureInfo.InvariantCulture, $"{number}. {step.Op}{(step.Id is { } id ? " " + id.ToString(CultureInfo.InvariantCulture) : string.Empty)}");
            text.AppendLine(step.Risk == nameof(AdminRisk.High) ? $" [High: {string.Join("; ", step.Reasons)}]" : string.Empty);
        }

        return text.ToString().TrimEnd();
    }
}
