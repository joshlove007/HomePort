using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plans;

/// <summary>What one step did, or would do, and whether it still fits the plan.</summary>
/// <param name="Now">The step's precondition as it is now: the item's ETag, <c>absent</c>, <c>exists</c> or <c>missing</c>.</param>
/// <param name="Changed">Something the step touches or leaves behind changed since the plan was made (or since the agent read it).</param>
/// <param name="HighRisks">The High-risk parts HomePort found in it, in its own words.</param>
/// <param name="ReloadsGate">After a commit, the gate has to load the change.</param>
internal sealed record StepResult(
    int Number, PlanStep Step, string Now, bool Changed, AdminError? Error, IReadOnlyList<string> HighRisks, IReadOnlyList<ItemChange> Changes, bool ReloadsGate)
{
    /// <summary>What the step left behind (<see cref="PlanSnapshots.Outcome"/>); kept with the step when a plan is made.</summary>
    public string? Outcome { get; init; }

    /// <summary>What it asks about on its own page (<see cref="AdminCall.ConfirmAsync"/>), so the Admin who approves it is asked too, whatever the risk.</summary>
    public IReadOnlyList<Auth.ConfirmGroup> Asks { get; init; } = [];

    /// <summary>What it makes less strict about an app, as it is saved now: the approval's question says so.</summary>
    public IReadOnlyList<GateLoosened> Loosens { get; init; } = [];

    /// <summary>For <c>address.update</c>: what HomePort warns about now, and what else depends on the new values.</summary>
    public AddressCheck? Address { get; init; }
}

/// <summary>
/// Runs a plan's steps, in order, through the very code the admin API's direct writes use (the tab rules, the gate's
/// checks, owners, audit), inside the caller's transaction: rolled back to make or preview a plan, committed to apply it.
/// Before each step it reads the step's precondition; before and after it reads what the step touches, so the approval
/// page shows the real change. It stops at the first refused step.
/// </summary>
internal static class PlanRunner
{
    public const string Absent = "absent";
    public const string Exists = "exists";
    public const string Missing = "missing";

    /// <summary>Why the steps run: to make a plan, to show it to an Admin, or to apply it.</summary>
    internal enum Mode
    {
        /// <summary>Checks each step's optional <c>ifMatch</c>; stops at the first refused step. Rolled back.</summary>
        Make,

        /// <summary>Checks the stored preconditions and outcomes, marking what changed but going on. Rolled back.</summary>
        Preview,

        /// <summary>Checks the stored preconditions and outcomes; stops at the first that changed or is refused.</summary>
        Apply,
    }

    /// <param name="ifMatches">For <see cref="Mode.Make"/>: per step, the ETag the agent read (null: don't check).</param>
    public static async Task<List<StepResult>> RunAsync(
        AdminCall call, IReadOnlyList<PlanStep> steps, Mode mode, IReadOnlyList<string?>? ifMatches, CancellationToken cancellationToken)
    {
        // Applying has one already. A plan that's being made or shown writes too, and is refused for the same.
        using var watch = RepairWatch.IsOpen(call.Db) ? null : new RepairWatch(call.Db);
        var results = new List<StepResult>();
        var createdCategories = new HashSet<int>();
        for (var i = 0; i < steps.Count; i++)
        {
            try
            {
                if (!await RunStepAsync(i))
                {
                    break;
                }
            }
            catch (JsonException)
            {
                // Settings the step needs, which can't be read. It wrote nothing that stays: whoever runs the steps rolls them back.
                results.Add(new(i + 1, steps[i], Missing, false, UnreadableSettings, [], [], false));
                break;
            }
        }

        return results;

        // False when the plan stops here.
        async Task<bool> RunStepAsync(int i)
        {
            var step = steps[i];
            // Every gate step goes by the gate's settings, and a null in them would only show half way.
            if (PlanOps.IsGate(step.Op) &&
                await call.Db.Settings.AsNoTracking().Where(s => s.Name == GateSettings.Section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken) is { } gate &&
                !Backups.SettingsCheck.CanBeRead(GateSettings.Section, gate))
            {
                throw new JsonException("The gate's settings can't be read.");
            }

            var notes = new List<string>();
            var (etag, now) = await PreconditionAsync(call, step, createdCategories, cancellationToken);
            var changed = mode == Mode.Make ? ifMatches?[i] is { } read && read != etag : step.Precondition != now;
            var touched = await PlanSnapshots.TouchesAsync(call, step, createdId: null, cancellationToken);
            var before = await PlanSnapshots.ReadAsync(call, touched, createdCategories, cancellationToken);
            if (changed && mode != Mode.Preview)
            {
                results.Add(new(i + 1, step, now, true, ChangedSince, notes, [], false));
                return false;
            }

            var asks = new List<Auth.ConfirmGroup>();
            var loosens = new List<GateLoosened>();
            AddressCheck? address = null;
            var (error, createdId, reloadsGate) = await ExecuteAsync(
                call with { HighRiskNotes = notes, LoosenedNotes = loosens, Confirmation = Auth.Confirmation.Noting(asks.Add) }, step, check => address = check, cancellationToken);
            if (error is null && await RepairWatch.RefusedAsync(call.Db, call.Caller, cancellationToken) is { Count: > 0 })
            {
                error = UnreadableSettings;
            }

            if (error is null && step.Op == PlanOps.CategoryCreate && createdId is { } category)
            {
                createdCategories.Add(category);
            }

            var after = error is null
                ? await PlanSnapshots.ReadAsync(call, [.. touched, .. await PlanSnapshots.TouchesAsync(call, step, createdId, cancellationToken)], createdCategories,
                    cancellationToken)
                : before;
            var outcome = PlanSnapshots.Outcome(before, after);
            changed |= error is null && mode != Mode.Make && step.Outcome != outcome;
            // Worked out for the Admin who looks or approves, so also whether their own device is in a trusted network.
            changed |= error is null && mode != Mode.Make && !(address?.Warnings ?? []).SequenceEqual(step.Warnings ?? []);
            if (changed && mode == Mode.Apply)
            {
                error = ChangedSince;
            }

            results.Add(new(i + 1, step, now, changed, error, [.. notes.Distinct()], PlanSnapshots.Diff(before, after), reloadsGate) { Outcome = outcome, Asks = asks, Loosens = loosens, Address = address });
            if (error is not null)
            {
                return false;
            }

            // Each step saved what it changed. The next one reads rows afresh, as a request of its own would: some writes
            // (clearing another default) bypass tracked copies, which would otherwise be stale.
            call.Db.ChangeTracker.Clear();
            return true;
        }
    }

    /// <summary>The refusal for a step that would write over settings that can't be read, or needs them. When the plan is made, and again when it's applied.</summary>
    public static readonly AdminError UnreadableSettings = new(StatusCodes.Status409Conflict,
        "These settings can't be read. An Admin sets them up again on their page first.", Code: "settings.unreadable");

    /// <summary>The refusal for a step whose item changed since the plan was made (or the agent read it).</summary>
    public static readonly AdminError ChangedSince = new(StatusCodes.Status412PreconditionFailed,
        "Something this step changes was changed since the plan was made. Make the plan again from what's there now.", Code: "plan.stale");

    /// <summary>
    /// What <paramref name="step"/> depends on, as it is now: the target's ETag, for an agent's <c>ifMatch</c>, and what the
    /// plan keeps: the target's identity (<see cref="Snapshot.Identity"/>, which leaves out ids that a re-run gives out
    /// again, such as a key of a category an earlier step made), <c>absent</c> or <c>exists</c> for a create, an order's ETag.
    /// </summary>
    public static async Task<(string ETag, string Kept)> PreconditionAsync(
        AdminCall call, PlanStep step, IReadOnlySet<int> createdCategories, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var id = step.Id ?? 0;
        async Task<string> IdentityAsync(string kind) =>
            (await PlanSnapshots.ReadAsync(call, [new ItemRef(kind, id)], createdCategories, cancellationToken)).FirstOrDefault()?.Identity ?? Missing;

        switch (step.Op)
        {
            case PlanOps.TabCreate:
                var tabName = NameIn(step);
                var tabTaken = tabName is not null && await db.Tabs.AnyAsync(t => t.Name == tabName, cancellationToken) ? Exists : Absent;
                return (tabTaken, tabTaken);
            case PlanOps.TabUpdate or PlanOps.TabDelete:
                return ((await TabsApiEndpoints.ViewAsync(call, id, cancellationToken))?.ETag ?? Missing, await IdentityAsync(ItemRef.Tab));
            case PlanOps.TabOrder:
                var tabOrder = ETags.For(await TabsApiEndpoints.OrderAsync(db, cancellationToken));
                return (tabOrder, tabOrder);
            case PlanOps.CategoryCreate:
                var categoryName = NameIn(step);
                var categoryTaken = categoryName is not null && await db.Categories.AnyAsync(c => c.Name == categoryName, cancellationToken) ? Exists : Absent;
                return (categoryTaken, categoryTaken);
            case PlanOps.CategoryUpdate or PlanOps.CategoryDelete:
                return ((await CategoriesApiEndpoints.ViewAsync(db, id, cancellationToken))?.ETag ?? Missing, await IdentityAsync(ItemRef.Category));
            case PlanOps.CategoryOrder:
                var categoryOrder = ETags.For(await CategoriesApiEndpoints.OrderAsync(db, cancellationToken));
                return (categoryOrder, categoryOrder);
            case PlanOps.GateAppUpdate or PlanOps.GateAppDelete:
                var app = await db.GatedApps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
                return (app is null ? Missing : GateApiEndpoints.View(app, await GateApiEndpoints.ContextAsync(call, cancellationToken)).ETag, await IdentityAsync(ItemRef.App));
            case PlanOps.AddressUpdate:
                return (ETags.For(await AddressEndpoints.ViewAsync(call, cancellationToken)), await PlanSnapshots.AddressIdentityAsync(call, settled: true, cancellationToken));
            default:
                // An import: each app it names as it is now (or that it isn't there), and the gate's LAN networks if it sets them.
                var (file, _) = GateImport.Read(step.BodyText);
                var named = await PlanSnapshots.ImportedAppsAsync(call, file, cancellationToken);
                var found = (await PlanSnapshots.ReadAsync(call, named.Select(n => n.Value).OfType<int>().Select(appId => new ItemRef(ItemRef.App, appId)),
                    createdCategories, cancellationToken)).ToDictionary(s => s.Key.Id, s => s.Identity);
                List<string> apps = [.. named.Select(n => n.Key + "=" + (n.Value is { } appId ? found[appId] : Absent))];

                var lan = file?.LanNetworks is null
                    ? null
                    : (await new SettingsStore(db, call.Time).GetAsync<GateSettings>(GateSettings.Section, cancellationToken)).LanNetworks;
                var import = ETags.For(new { apps, lan });
                return (import, import);
        }
    }

    /// <summary>The <c>name</c> a create step's body gives, trimmed; null without one.</summary>
    internal static string? NameIn(PlanStep step) =>
        step.Body is { ValueKind: System.Text.Json.JsonValueKind.Object } body &&
        body.EnumerateObject().FirstOrDefault(p => p.NameEquals("name") || string.Equals(p.Name, "name", StringComparison.OrdinalIgnoreCase)) is
            { Value.ValueKind: System.Text.Json.JsonValueKind.String } name && !string.IsNullOrWhiteSpace(name.Value.GetString())
            ? name.Value.GetString()!.Trim()
            : null;

    private static async Task<(AdminError? Error, int? CreatedId, bool ReloadsGate)> ExecuteAsync(
        AdminCall call, PlanStep step, Action<AddressCheck?> noteAddress, CancellationToken cancellationToken)
    {
        var id = step.Id ?? 0;
        switch (step.Op)
        {
            case PlanOps.TabCreate or PlanOps.TabUpdate:
            {
                var (body, sent, unreadable) = ApiBody.Parse<TabBody>(step.Body ?? default);
                if (body is null)
                {
                    return (Unreadable(unreadable!), null, false);
                }

                // Plans are kept and shown. Whoever approves one confirms it's them on its page.
                if (body.CurrentPassword is not null || body.Code is not null)
                {
                    return (Unreadable("Leave currentPassword and code out of a plan."), null, false);
                }

                if (step.Category is { } categoryName)
                {
                    var key = await call.Db.Categories.Where(c => c.Name == categoryName).Select(c => (int?)c.CategoryId).FirstOrDefaultAsync(cancellationToken);
                    if (key is null)
                    {
                        return (new AdminError(StatusCodes.Status422UnprocessableEntity, "There's no category with that name.", Code: "tab.category-not-found"), null, false);
                    }

                    body.CategoryId = key;
                    sent.Add("categoryId");
                }

                if (step.Op == PlanOps.TabCreate)
                {
                    var (tab, error, errors) = await TabsApiEndpoints.CreateTabAsync(call, body, sent, cancellationToken);
                    return (WithFields(error, errors), tab?.Id, false);
                }

                var edit = await TabsApiEndpoints.UpdateTabAsync(call, id, body, sent, ifMatch: null, cancellationToken);
                return (WithFields(edit.Error, edit.Errors), null, edit.GateChanged);
            }

            case PlanOps.TabDelete:
            {
                var (gateChanged, error) = await TabsApiEndpoints.DeleteTabAsync(call, id, ifMatch: null, cancellationToken);
                return (error, null, gateChanged);
            }

            case PlanOps.TabOrder or PlanOps.CategoryOrder:
            {
                var (body, _, unreadable) = ApiBody.Parse<TabsApiEndpoints.OrderBody>(step.Body ?? default);
                if (body?.Ids is not { } ids)
                {
                    return (Unreadable(unreadable ?? "Send { \"ids\": [...] }: every id once, in the new order."), null, false);
                }

                var error = step.Op == PlanOps.TabOrder
                    ? await TabsApiEndpoints.ReorderTabsAsync(call, ids, ifMatch: null, cancellationToken)
                    : await CategoriesApiEndpoints.ReorderCategoriesAsync(call, ids, ifMatch: null, cancellationToken);
                return (error, null, false);
            }

            case PlanOps.CategoryCreate or PlanOps.CategoryUpdate:
            {
                var (body, sent, unreadable) = ApiBody.Parse<CategoriesApiEndpoints.CategoryBody>(step.Body ?? default);
                if (body is null)
                {
                    return (Unreadable(unreadable!), null, false);
                }

                var (category, error) = step.Op == PlanOps.CategoryCreate
                    ? await CategoriesApiEndpoints.CreateCategoryAsync(call, body, sent, cancellationToken)
                    : await CategoriesApiEndpoints.UpdateCategoryAsync(call, id, body, sent, ifMatch: null, cancellationToken);
                return (error, category?.Id, false);
            }

            case PlanOps.CategoryDelete:
                return (await CategoriesApiEndpoints.DeleteCategoryAsync(call, id, ifMatch: null, cancellationToken), null, false);

            case PlanOps.GateAppDelete:
            {
                var error = await GateApiEndpoints.DeleteAppAsync(call, id, ifMatch: null, cancellationToken);
                return (error, null, error is null);
            }

            case PlanOps.GateAppUpdate:
            {
                var (patch, readError) = GateImport.ReadApp(step.BodyText);
                if (patch is null)
                {
                    return (Unreadable(readError!), null, false);
                }

                var edit = await GateApiEndpoints.UpdateAppAsync(call, id, patch, ifMatch: null, cancellationToken);
                var error = edit.Problems is { Count: > 0 } problems
                    ? new AdminError(StatusCodes.Status422UnprocessableEntity, string.Join(" ", problems), Code: "validation")
                    : edit.Error;
                return (error, null, error is null && edit.Outcome != "No change");
            }

            case PlanOps.AddressUpdate:
            {
                var (error, check) = await AddressEndpoints.StepAsync(call, step.Body, cancellationToken);
                noteAddress(check);
                return (error, null, false);
            }

            default:
            {
                var options = call.Services.GetRequiredService<HomePortOptions>();
                var (imported, error) = await GateImport.ImportAsync(call.Db, call.Caller, call.Time, options, step.BodyText, (group, token) => call.ConfirmAsync(group, token), call);
                error ??= imported.Errors.Count > 0
                    ? new AdminError(StatusCodes.Status422UnprocessableEntity, string.Join(" ", imported.Errors), Code: "validation")
                    : GateApiEndpoints.IsHighRisk(imported) ? GateApiEndpoints.HighRisk(call, GateApiEndpoints.ImportRisk) : null;
                return (error, null, error is null);
            }
        }
    }

    private static AdminError Unreadable(string message) => new(StatusCodes.Status422UnprocessableEntity, message, Code: "validation");

    /// <summary>A refusal with its per-field messages in one sentence, since a step answers with one message.</summary>
    private static AdminError? WithFields(AdminError? error, Dictionary<string, string[]>? errors) =>
        error is not null && errors is { Count: > 0 }
            ? error with { Message = string.Join(" ", errors.SelectMany(field => field.Value)), Code = error.Code ?? "validation" }
            : error;
}
