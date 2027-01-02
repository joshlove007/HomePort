using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.AdminApi;
using HomePort.Web.Dock;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// <c>/api/admin/v1/tabs</c> (docs/admin-api.md "Tabs, categories and groups"): read with <c>read</c>, change with
/// <c>config:apply</c>, through the same rules as the tab editor and the Organizr-compatible routes (<see cref="TabRules"/>,
/// <see cref="AppAddresses"/> for a tab with an app address on the gate, <see cref="TabRules.CheckDocked"/> for a docked
/// one). Showing a tab to more people or loosening its frame is High risk (<see cref="TabRisk"/>) and needs
/// <c>admin:high</c> from a token. A token limited to one owner changes only that owner's tabs, and what it adds is that
/// owner's. Every change is audited with the call's Via.
/// </summary>
internal static class TabsApiEndpoints
{
    internal sealed record TabList(IReadOnlyList<TabView> Items);

    internal sealed record TabChange(string Message, TabView Tab);

    /// <summary>Every tab's id, in menu order: what <c>PUT /tabs/order</c> takes and answers.</summary>
    internal sealed record TabOrder(IReadOnlyList<int> Ids);

    internal sealed class OrderBody
    {
        public List<int>? Ids { get; set; }
    }

    public static void MapTabsAdminApi(this RouteGroupBuilder api)
    {
        var tabs = api.MapGroup("/tabs").WithTags("Tabs");

        tabs.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("tabs.list")
            .WithSummary("Every tab in menu order, with its owner, app address on the gate and whether it's docked")
            .Produces<TabList>();

        tabs.MapGet("/{id:int}", GetAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("tabs.get")
            .WithSummary("One tab, with its ETag")
            .Produces<TabView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        tabs.MapPost("/", CreateAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, ownItems: true)
            .WithIdempotency()
            .WithName("tabs.create")
            .WithSummary("Add a tab. Frame security looser than Recommended needs admin:high")
            .Accepts<TabBody>("application/json")
            .Produces<TabView>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        tabs.MapPatch("/{id:int}", PatchAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, ownItems: true)
            .WithName("tabs.update")
            .WithSummary("Change the fields the body gives. Showing the tab to more people or loosening its frame needs admin:high")
            .Accepts<TabBody>("application/json")
            .Produces<TabChange>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        tabs.MapDelete("/{id:int}", DeleteAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, ownItems: true)
            .WithName("tabs.delete")
            .WithSummary("Delete a tab. One with an app address on the gate takes an Admin's session")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        tabs.MapPut("/by-name/{name}", PutByNameAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, ownItems: true)
            .WithName("tabs.put-by-name")
            .WithSummary("Add the tab with this name, or change the fields the body gives when there is one; takes If-Match")
            .Accepts<TabBody>("application/json")
            .Produces<TabChange>()
            .Produces<TabView>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        tabs.MapPost("/{id:int}/frame-check", FrameCheckAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("tabs.frame-check")
            .WithSummary("Whether the tab's app lets HomePort show it inside the portal; the portal remembers the answer")
            .Produces<FrameCheckAnswer>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        tabs.MapGet("/{id:int}/reachable", ReachableAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("tabs.reachable")
            .WithSummary("Whether the tab's app answers HomePort: up, down or unknown (kept for 30 seconds; ?fresh=true asks again)")
            .Produces<ReachableAnswer>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        tabs.MapGet("/order", GetOrderAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("tabs.order.get")
            .WithSummary("Every tab's id in menu order, with its ETag")
            .Produces<TabOrder>();

        tabs.MapPut("/order", PutOrderAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("tabs.order.update")
            .WithSummary("Put the tabs in a new order: every tab's id once")
            .Accepts<OrderBody>("application/json")
            .Produces<TabOrder>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> ListAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var tabs = await call.Db.Tabs.AsNoTracking().OrderBy(t => t.Order).ThenBy(t => t.Id).ToListAsync(cancellationToken);
        var context = await ContextAsync(call, cancellationToken);
        return TypedResults.Ok(new TabList([.. tabs.Select(context.View)]));
    }

    private static async Task<IResult> GetAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (await call.Db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is not { } tab)
        {
            return NotFound.ToProblem();
        }

        var view = (await ContextAsync(call, cancellationToken)).View(tab);
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> CreateAsync(AdminCall call, HttpRequest request, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<TabBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        call = await WithProofAsync(call, body, sent, request.HttpContext);
        Tab? tab = null;
        Dictionary<string, string[]>? errors = null;
        var error = await AdminWrite.RunAsync(call, async () =>
        {
            (tab, var refused, errors) = await CreateTabAsync(call, body, sent, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            return Refusal(error, errors);
        }

        var view = (await ContextAsync(call, cancellationToken)).View(tab!);
        return ETags.With(TypedResults.Created($"{AdminApiEndpoints.BasePath}/tabs/{view.Id}", view), view.ETag);
    }

    // What the person sent to confirm it's them, for an address on a new site (TabSites).
    private static async Task<AdminCall> WithProofAsync(AdminCall call, TabBody body, HashSet<string> sent, HttpContext http) =>
        sent.Contains("url") || sent.Contains("localUrl")
            ? await Auth.Oidc.SignInProof.ForCallAsync(call, http, ConfirmGroup.Apps, body.Code, body.CurrentPassword, "making a tab lead to a new site")
            : call;

    /// <summary>
    /// Adds a tab from <paramref name="body"/> (the fields in <paramref name="sent"/>), inside the caller's transaction: the
    /// rules, the risk, the owner and the audit entry, as <c>POST /tabs</c> and a plan's <c>tab.create</c> step make it.
    /// </summary>
    internal static async Task<(Tab? Tab, AdminError? Error, Dictionary<string, string[]>? Errors)> CreateTabAsync(
        AdminCall call, TabBody body, HashSet<string> sent, CancellationToken cancellationToken)
    {
        var db = call.Db;
        if (sent.Contains("ownerRef") && call.MaySetOwnerRef(body.OwnerRef) is { } ownerRef)
        {
            return (null, ownerRef, null);
        }

        var tab = await TabRules.NewForEditorAsync(db, cancellationToken);
        tab.Owner = call.OwnerForNew;
        var errors = body.ApplyTo(tab, sent, await GroupsAsync(db, cancellationToken));
        if (errors.Count > 0)
        {
            return (null, Unusable, errors);
        }

        TabRules.NormalizeFrameSecurity(tab);
        var refused = await TabRules.ValidateAsync(db, tab, cancellationToken)
            ?? await CheckCategoryAsync(db, tab.CategoryId, cancellationToken)
            // A new tab starts from Recommended, as in the tab editor.
            ?? (TabRisk.LoosensFrame(new Tab { Name = string.Empty }, tab, await PortalAsync(call, cancellationToken), dock: null)
                ? HighRisk(call, "Frame security looser than Recommended") : null)
            ?? VariableRisk(call, before: null, tab)
            ?? await MayTakeDefaultAsync(call, tab, cancellationToken)
            ?? await TabSites.CheckAsync(db, call.Services.GetRequiredService<HomePortOptions>(), TabSites.Changed(tab), token => call.ConfirmAsync(ConfirmGroup.Apps, token), cancellationToken);
        if (refused is not null)
        {
            return (null, refused, null);
        }

        await TabsAdmin.CreateTabAsync(db, tab, cancellationToken);
        AdminAudit.Add(call, "tab.create", AdminAudit.Describe("Tab", tab.Id, tab.Name));
        await db.SaveChangesAsync(cancellationToken);
        return (tab, null, null);
    }

    private static async Task<IResult> PatchAsync(
        AdminCall call, int id, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<TabBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        call = await WithProofAsync(call, body, sent, request.HttpContext);
        TabEdit? edit = null;
        var error = await AdminWrite.RunAsync(call, async () =>
        {
            edit = await UpdateTabAsync(call, id, body, sent, ifMatch, cancellationToken);
            return edit.Error;
        }, cancellationToken);
        return error is not null ? Refusal(error, edit?.Errors) : await EditedAsync(call, id, edit!, cancellationToken);
    }

    /// <summary>The answer to a saved edit of tab <paramref name="id"/>, once the gate follows it.</summary>
    private static async Task<IResult> EditedAsync(AdminCall call, int id, TabEdit edit, CancellationToken cancellationToken)
    {
        if (edit.GateChanged)
        {
            // Saved: the gate must follow even if the caller has gone.
            await call.Services.GetRequiredService<GateConfig>().ReloadAsync(CancellationToken.None);
        }

        call.Db.ChangeTracker.Clear();
        var saved = await call.Db.Tabs.AsNoTracking().FirstAsync(t => t.Id == id, cancellationToken);
        var view = (await ContextAsync(call, cancellationToken)).View(saved);
        var message = edit.Changed.Count == 0 ? "No change" : "Updated: " + string.Join(", ", edit.Changed.Select(ApiName).Distinct());
        return ETags.With(TypedResults.Ok(new TabChange(message, view)), view.ETag);
    }

    /// <summary>
    /// <c>PUT /tabs/by-name/{name}</c>: what an agent applying a config file sends for each tab, so sending it twice does
    /// nothing new. The tab with that name (ignoring case) gets the fields the body gives, as <c>PATCH</c>; without one, a
    /// new tab is made from the body, as <c>POST</c>. Renaming stays explicit, with <c>PATCH /tabs/{id}</c>.
    /// </summary>
    private static async Task<IResult> PutByNameAsync(
        AdminCall call, string name, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<TabBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        name = NameAsTyped(request.HttpContext, name).Trim();
        if (sent.Contains("name") && !UserRules.SameIdentifier(body.Name?.Trim(), name))
        {
            return ApiBody.Invalid("The body's name isn't the one in the address. Rename a tab with PATCH /tabs/{id}.");
        }

        sent.Remove("name");
        call = await WithProofAsync(call, body, sent, request.HttpContext);
        Tab? created = null;
        int? existing = null;
        TabEdit? edit = null;
        Dictionary<string, string[]>? errors = null;
        var error = await AdminWrite.RunAsync(call, async () =>
        {
            // The column is NOCASE, so this finds the name without regard to case, as the name rules compare it.
            existing = await call.Db.Tabs.Where(t => t.Name == name).Select(t => (int?)t.Id).FirstOrDefaultAsync(cancellationToken);
            if (existing is { } id)
            {
                edit = await UpdateTabAsync(call, id, body, sent, ifMatch, cancellationToken);
                return edit.Error;
            }

            if (!string.IsNullOrWhiteSpace(ifMatch))
            {
                return new AdminError(StatusCodes.Status412PreconditionFailed, "There's no tab with that name any more.", Code: "precondition-failed");
            }

            body.Name = name;
            (created, var refused, errors) = await CreateTabAsync(call, body, new HashSet<string>(sent, sent.Comparer) { "name" }, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            return Refusal(error, edit?.Errors ?? errors);
        }

        if (existing is { } edited)
        {
            return await EditedAsync(call, edited, edit!, cancellationToken);
        }

        var view = (await ContextAsync(call, cancellationToken)).View(created!);
        return ETags.With(TypedResults.Created($"{AdminApiEndpoints.BasePath}/tabs/{view.Id}", view), view.ETag);
    }

    /// <summary>ASP.NET keeps encoded slashes in route values; decode the raw segment once, without decoding a literal %2F twice.</summary>
    private static string NameAsTyped(HttpContext http, string routeValue)
    {
        var target = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(target))
        {
            target = http.Request.Path.ToUriComponent();
        }

        var path = target.Split('?', 2)[0].TrimEnd('/');
        var segment = path[(path.LastIndexOf('/') + 1)..];
        var asRouted = Uri.UnescapeDataString(segment.Replace("%2F", "%252F", StringComparison.Ordinal)
            .Replace("%2f", "%252f", StringComparison.Ordinal));
        return asRouted == routeValue ? Uri.UnescapeDataString(segment) : routeValue;
    }

    internal sealed record FrameCheckAnswer(string Verdict, string Message, bool SuggestNewWindow);

    internal sealed record ReachableAnswer(string State);

    /// <summary>
    /// Checks tab <paramref name="id"/>'s address as the tab editor's "Can it show inside HomePort?" does, for a portal on
    /// HomePort's public address (the request's when that isn't set), and keeps the answer for the portal. It counts
    /// against the token owner's checks per minute and is audited with the token.
    /// </summary>
    private static async Task<IResult> FrameCheckAsync(AdminCall call, int id, HttpRequest request, CancellationToken cancellationToken)
    {
        if (await call.Db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is not { } tab)
        {
            return NotFound.ToProblem();
        }

        if (call.MayChange(tab.Owner) is { } notYours)
        {
            return notYours.ToProblem();
        }

        var portal = Portal(call, request);
        if (await FrameCheckGate.RunAsync(call.Services, call.Caller, tab.Url, portal, komga: null, cancellationToken, call.Via.Stamp) is not { } result)
        {
            return new AdminError(StatusCodes.Status429TooManyRequests, FrameCheckGate.LimitMessage, Code: "rate-limited").ToProblem();
        }

        var gone = await AdminWrite.RunAsync(call.Db, async () =>
        {
            await TabFrameHints.RecordAsync(call.Db, call.Services.GetRequiredService<SettingsStore>(), id, tab.Url, portal, result.Verdict, cancellationToken);
            return null;
        }, cancellationToken);
        if (gone is not null)
        {
            return gone.ToProblem();
        }

        return TypedResults.Ok(new FrameCheckAnswer(result.Verdict.ToString().ToLowerInvariant(), result.Message, result.SuggestNewWindow));
    }

    /// <summary>
    /// Whether tab <paramref name="id"/>'s app answers, as the portal asks (<see cref="TabReachability"/>, with its kept
    /// answers and limits). Only the address as stored is contacted: one with variables, or that isn't http(s), is unknown.
    /// </summary>
    private static async Task<IResult> ReachableAsync(AdminCall call, int id, bool? fresh, HttpContext http, CancellationToken cancellationToken)
    {
        if (await call.Db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is not { } tab)
        {
            return NotFound.ToProblem();
        }

        http.Response.Headers.CacheControl = "no-store";
        var stored = (string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url)?.Trim();
        if (stored is null || stored.Contains('{', StringComparison.Ordinal) || !FrameCheck.IsCheckableUrl(stored, out var target))
        {
            return TypedResults.Ok(new ReachableAnswer(TabsEndpoints.StateName(Reachability.Unknown)));
        }

        var caller = TabReachability.CallerKey(call.Caller.Id, http.Connection.RemoteIpAddress);
        return await call.Services.GetRequiredService<TabReachability>().CheckAsync(id, target, caller, fresh == true, cancellationToken) is { } state
            ? TypedResults.Ok(new ReachableAnswer(TabsEndpoints.StateName(state)))
            : new AdminError(StatusCodes.Status429TooManyRequests, FrameCheckGate.LimitMessage, Code: "rate-limited").ToProblem();
    }

    /// <summary>The portal a frame check asks for: HomePort's public address, or the request's when that isn't set.</summary>
    private static Uri Portal(AdminCall call, HttpRequest request) =>
        call.Services.GetRequiredService<HomePortOptions>().PublicUrl is { Length: > 0 } publicUrl && Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal)
            ? new Uri(portal.GetLeftPart(UriPartial.Authority))
            : new Uri($"{request.Scheme}://{request.Host}");

    /// <summary>What <see cref="UpdateTabAsync"/> did: the columns it changed, whether the gate must reload, or why not.</summary>
    internal sealed record TabEdit(List<string> Changed, bool GateChanged, AdminError? Error, Dictionary<string, string[]>? Errors = null);

    /// <summary>
    /// Changes tab <paramref name="id"/> as <c>PATCH /tabs/{id}</c> and a plan's <c>tab.update</c> step do, inside the
    /// caller's transaction. The caller reloads the gate after the commit when <see cref="TabEdit.GateChanged"/>.
    /// </summary>
    internal static async Task<TabEdit> UpdateTabAsync(
        AdminCall call, int id, TabBody body, HashSet<string> sent, string? ifMatch, CancellationToken cancellationToken)
    {
        var db = call.Db;
        if (await db.Tabs.FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is not { } tab)
        {
            return new([], false, NotFound);
        }

        var context = await ContextAsync(call, cancellationToken);
        var current = context.View(tab);
        if (ETags.Mismatch(current.ETag, ifMatch) is { } changedSince)
        {
            return new([], false, changedSince);
        }

        if ((call.MayChange(tab.Owner) ?? (sent.Contains("ownerRef") ? call.MaySetOwnerRef(body.OwnerRef) : null)) is { } notYours)
        {
            return new([], false, notYours);
        }

        // Both copies normalized, so only what the body changes counts as a change.
        var before = Copy(db, tab);
        var edited = Copy(db, tab);
        TabRules.NormalizeFrameSecurity(before);
        var errors = body.ApplyTo(edited, sent, await GroupsAsync(db, cancellationToken));
        if (errors.Count > 0)
        {
            return new([], false, Unusable, errors);
        }

        TabRules.NormalizeFrameSecurity(edited);
        // While the docked apps can't be read, any tab in a frame may have a pairing an Admin granted.
        // And one that was docked through the gate is an Admin's to pair again or not.
        var mayBeDocked = context.Docks.WasGated(id) || (context.Docks.Damaged &&
            (before.Type == TabType.Iframe || edited.Type == TabType.Iframe || await db.GatedApps.AnyAsync(app => app.TabId == id, cancellationToken)));
        var refused = (sent.Contains("name") ? await TabRules.CheckNameAsync(db, edited.Name, edited.Id, cancellationToken) : null)
            ?? (sent.Contains("url") || sent.Contains("localUrl") || edited.Type != before.Type ? TabRules.CheckUrls(edited) : null)
            ?? (sent.Contains("image") ? TabRules.CheckImage(edited.Image) : null)
            ?? TabRules.CheckRange(edited)
            ?? (sent.Contains("categoryId") ? await CheckCategoryAsync(db, edited.CategoryId, cancellationToken) : null)
            ?? TabRules.CheckDocked(before, edited, current.Docked)
            // An Admin's Dock pairing reaches whoever sees the tab, so trust doesn't widen a docked one.
            ?? (!TabRisk.ShowsToMore(before, edited) ? null
                : current.Docked || mayBeDocked ? call.HighRisk("Showing a tab to more people", Refusal("Showing a tab to more people"))
                : HighRisk(call, "Showing a tab to more people"))
            ?? (TabRisk.LoosensFrame(before, edited, await PortalAsync(call, cancellationToken), context.Docks.Apps.GetValueOrDefault(id))
                ? HighRisk(call, "Loosening a tab's frame security") : null)
            // A Dock pairing was an Admin's grant to an app, so bringing one back always needs approval.
            ?? (TabRisk.RestoresDock(before, edited, context.Docks.Apps.GetValueOrDefault(id))
                ? call.HighRisk("Bringing back a tab's Dock pairing", Refusal("Bringing back a tab's Dock pairing")) : null)
            // Switching off an active pairing (by how the tab opens, or turning the tab off) is the Admin's too.
            ?? (call.OnlyTrusted && (TabRisk.RestoresDock(edited, before, context.Docks.Apps.GetValueOrDefault(id)) ||
                    (current.Docked && before.Enabled && !edited.Enabled))
                ? call.HighRisk("Switching off a tab's Dock pairing", Refusal("Switching off a tab's Dock pairing")) : null)
            ?? (mayBeDocked && (TabRisk.TouchesDock(before, edited) || (call.OnlyTrusted && before.Enabled && !edited.Enabled))
                ? call.HighRisk("Changing a tab that may be docked", Refusal("Changing a tab that may be docked, until an Admin has repaired or paired it,")) : null)
            ?? VariableRisk(call, before, edited)
            ?? await MayTakeDefaultAsync(call, edited, cancellationToken)
            ?? await TabSites.CheckAsync(db, call.Services.GetRequiredService<HomePortOptions>(), TabSites.Changed(edited, before), token => call.ConfirmAsync(ConfirmGroup.Apps, token), cancellationToken);
        if (refused is not null)
        {
            return new([], false, refused);
        }

        var changed = await TabsAdmin.UpdateTabAsync(db, tab, edited, cancellationToken);
        if (changed.Count == 0)
        {
            return new(changed, false, null);
        }

        var lastAudit = await AdminAudit.LastIdAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        // A tab with an app address on the gate: kept in step, and only an Admin may change how it opens or who sees it.
        var (gateChanged, addressError) = await AppAddresses.SyncFromApiAsync(db, call.Services, call.Caller, call.Time, tab, call.Via.Stamp);
        if (addressError is not null)
        {
            return new(changed, false, addressError);
        }

        if (tab.Url != edited.Url && !changed.Contains(nameof(Tab.Url)))
        {
            // The tab got its app's own address back when its app address went.
            changed.Add(nameof(Tab.Url));
        }

        // AppAddresses audits the gate changes this makes without a Via; they're part of this call's change.
        await AdminAudit.StampViaAsync(call, lastAudit, cancellationToken);
        AdminAudit.Add(call, "tab.update", AdminAudit.Describe("Tab", tab.Id, tab.Name, changed));
        await db.SaveChangesAsync(cancellationToken);
        return new(changed, gateChanged, null);
    }

    private static async Task<IResult> DeleteAsync(AdminCall call, int id, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var gateChanged = false;
        var error = await AdminWrite.RunAsync(call, async () =>
        {
            (gateChanged, var refused) = await DeleteTabAsync(call, id, ifMatch, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        if (gateChanged)
        {
            await call.Services.GetRequiredService<GateConfig>().ReloadAsync(CancellationToken.None);
        }

        return TypedResults.NoContent();
    }

    /// <summary>
    /// Deletes tab <paramref name="id"/> as <c>DELETE /tabs/{id}</c> and a plan's <c>tab.delete</c> step do, inside the
    /// caller's transaction; the caller reloads the gate after the commit when it says so.
    /// </summary>
    internal static async Task<(bool GateChanged, AdminError? Error)> DeleteTabAsync(AdminCall call, int id, string? ifMatch, CancellationToken cancellationToken)
    {
        var db = call.Db;
        if (await db.Tabs.FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is not { } tab)
        {
            return (false, NotFound);
        }

        if (ETags.Mismatch((await ContextAsync(call, cancellationToken)).View(tab).ETag, ifMatch) is { } changedSince)
        {
            return (false, changedSince);
        }

        if (call.MayChange(tab.Owner) is { } notYours)
        {
            return (false, notYours);
        }

        var settings = call.Services.GetRequiredService<SettingsStore>();
        // Deleting forgets a Dock pairing an Admin granted, so a trusted token needs approval for it.
        // So does any tab while nobody can tell which ones have a pairing.
        if (call.OnlyTrusted && await DockApps.LoadAsync(db, settings, cancellationToken) is var docks && (docks.Damaged || docks.Apps.ContainsKey(tab.Id) || docks.PairAgain.ContainsKey(tab.Id)) &&
            call.HighRisk("Deleting a tab with a Dock pairing", Refusal("Deleting a tab with a Dock pairing")) is { } paired)
        {
            return (false, paired);
        }

        var lastAudit = await AdminAudit.LastIdAsync(db, cancellationToken);
        // Its app address on the gate goes with it, which only an Admin may do (as in the tab editor).
        var (gateChanged, refused) = await AppAddresses.RemoveForDeletedTabAsync(db, call.Caller, call.Time, tab, call.Via.Stamp);
        if (refused is not null)
        {
            return (false, refused);
        }

        var tabId = tab.Id;
        await TabsAdmin.DeleteTabAsync(db, tab, cancellationToken);
        // AppAddresses audits the gate changes this makes without a Via; they're part of this call's change.
        await AdminAudit.StampViaAsync(call, lastAudit, cancellationToken);
        AdminAudit.Add(call, "tab.delete", AdminAudit.Describe("Tab", tabId, tab.Name));
        await db.SaveChangesAsync(cancellationToken);
        await TabFrameHints.ForgetAsync(db, settings, id, cancellationToken);
        await DockApps.ForgetAsync(db, settings, id, cancellationToken);
        return (gateChanged, null);
    }

    private static async Task<IResult> GetOrderAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var order = await OrderAsync(call.Db, cancellationToken);
        return ETags.With(TypedResults.Ok(order), ETags.For(order));
    }

    private static async Task<IResult> PutOrderAsync(
        AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, _, problem) = await ApiBody.ReadAsync<OrderBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (body.Ids is not { } ids)
        {
            return ApiBody.Invalid("Send { \"ids\": [...] }: every tab's id once, in the new order.");
        }

        var db = call.Db;
        var error = await AdminWrite.RunAsync(db, () => ReorderTabsAsync(call, ids, ifMatch, cancellationToken), cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var order = await OrderAsync(db, cancellationToken);
        return ETags.With(TypedResults.Ok(order), ETags.For(order));
    }

    /// <summary>Puts the tabs in the order <paramref name="ids"/> gives, as <c>PUT /tabs/order</c> and a plan's <c>tab.order</c> step do.</summary>
    internal static async Task<AdminError?> ReorderTabsAsync(AdminCall call, IReadOnlyList<int> ids, string? ifMatch, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var current = await OrderAsync(db, cancellationToken);
        if (ETags.Mismatch(ETags.For(current), ifMatch) is { } changedSince)
        {
            return changedSince;
        }

        if (ids.Count != current.Ids.Count || ids.Distinct().Count() != ids.Count || ids.Except(current.Ids).Any())
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "Send every tab's id once, in the new order.", Code: "validation");
        }

        // A call limited to one owner moves only that owner's tabs: everyone else's keep their order among themselves.
        if (call.OwnerScope is not null &&
            call.MayReorder(ids, current.Ids, await db.Tabs.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Owner, cancellationToken)) is { } notYours)
        {
            return notYours;
        }

        await TabsAdmin.ReorderTabAsync(db, ids, cancellationToken);
        AdminAudit.Add(call, "tab.reorder", $"{ids.Count} tab(s)");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Tab <paramref name="id"/> as the API shows it, or null; for plans' preconditions and their before and after.</summary>
    internal static async Task<TabView?> ViewAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        await call.Db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is { } tab
            ? (await ContextAsync(call, cancellationToken)).View(tab)
            : null;

    /// <summary>What a tab's view needs besides the tab: the gated apps made for tabs, and the docked tabs.</summary>
    private sealed record ViewContext(Dictionary<int, int> GatedApps, DockApps Docks)
    {
        public TabView View(Tab tab) => TabView.From(tab, GatedApps.TryGetValue(tab.Id, out var app) ? app : null,
            Docks.Apps.TryGetValue(tab.Id, out var dock) && DockApps.Applies(tab, dock));
    }

    private static async Task<ViewContext> ContextAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var apps = await call.Db.GatedApps.AsNoTracking().Where(a => a.TabId != null)
            .Select(a => new { TabId = a.TabId!.Value, a.Id }).ToListAsync(cancellationToken);
        var docks = await DockApps.LoadAsync(call.Db, call.Services.GetRequiredService<SettingsStore>(), cancellationToken);
        return new ViewContext(apps.GroupBy(a => a.TabId).ToDictionary(g => g.Key, g => g.Min(a => a.Id)), docks);
    }

    internal static async Task<TabOrder> OrderAsync(HomePortDb db, CancellationToken cancellationToken) =>
        new(await db.Tabs.AsNoTracking().OrderBy(t => t.Order).ThenBy(t => t.Id).Select(t => t.Id).ToListAsync(cancellationToken));

    private static async Task<List<(int Id, string Name)>> GroupsAsync(HomePortDb db, CancellationToken cancellationToken) =>
        [.. (await db.Groups.AsNoTracking().OrderBy(g => g.Id).Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken)).Select(g => (g.Id, g.Name))];

    private static Task<PortalSettings> PortalAsync(AdminCall call, CancellationToken cancellationToken) =>
        call.Services.GetRequiredService<SettingsStore>().GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken);

    private static Tab Copy(HomePortDb db, Tab tab) => (Tab)db.Entry(tab).CurrentValues.ToObject();

    /// <summary>A category the tab can be in: 0 (none, shown as Unsorted) or one that exists.</summary>
    private static async Task<AdminError?> CheckCategoryAsync(HomePortDb db, int categoryId, CancellationToken cancellationToken) =>
        categoryId == 0 || await db.Categories.AnyAsync(c => c.CategoryId == categoryId, cancellationToken)
            ? null
            : new AdminError(StatusCodes.Status422UnprocessableEntity, "There's no category with that categoryId (GET /categories lists them; 0 is none).", Code: "tab.category-not-found");

    /// <summary>Making a tab the default takes the flag from the current default: a call limited to one owner only takes it from that owner's tabs.</summary>
    private static async Task<AdminError?> MayTakeDefaultAsync(AdminCall call, Tab tab, CancellationToken cancellationToken)
    {
        if (!tab.IsDefault || !TabRules.OpensInPortal(tab) || call.OwnerScope is null)
        {
            return null;
        }

        var owners = await call.Db.Tabs.Where(t => t.Id != tab.Id && t.IsDefault).Select(t => t.Owner).ToListAsync(cancellationToken);
        return owners.Select(call.MayChange).FirstOrDefault(refusal => refusal is not null);
    }

    /// <summary>A token without <c>admin:high</c> is refused; people (sessions) may, as in the tab editor. A plan notes it.</summary>
    private static AdminError? HighRisk(AdminCall call, string what) =>
        call.HighRiskOnOwnItem(what, Refusal(what));

    private static string Refusal(string what) => $"{what} is High risk: it needs a token with admin:high, or a person in the tab editor.";

    // A variable can send the viewer's name, email or Komga cookie to the address. So a trusted token needs approval to
    // set such an address without config:apply, or to show such a tab to more people (before is null for a new tab).
    private static AdminError? VariableRisk(AdminCall call, Tab? before, Tab after) =>
        call.Trust is not null && HasVariables(after) && (before is null
            ? call.OnlyTrusted
            : (call.OnlyTrusted && (after.Url != before.Url || after.LocalUrl != before.LocalUrl)) || TabRisk.ShowsToMore(before, after))
            ? call.HighRisk("A tab address with variables", Refusal("A tab address with variables"))
            : null;

    private static bool HasVariables(Tab tab) =>
        tab.Url?.Contains('{', StringComparison.Ordinal) == true || tab.LocalUrl?.Contains('{', StringComparison.Ordinal) == true;

    /// <summary>A changed field's name in the API's words, for the answer's message (the audit keeps the column names).</summary>
    private static string ApiName(string property) => property switch
    {
        nameof(Tab.Type) or nameof(Tab.SameWindow) => "opens",
        nameof(Tab.GroupId) => "group",
        nameof(Tab.GroupIdMax) => "groupMax",
        nameof(Tab.IsDefault) => "default",
        nameof(Tab.IframeSecurity) => "frameSecurity",
        nameof(Tab.IframeSandbox) => "sandbox",
        nameof(Tab.IframeAllow) => "allow",
        nameof(Tab.IframeReferrerPolicy) => "referrerPolicy",
        _ => char.ToLowerInvariant(property[0]) + property[1..],
    };

    /// <summary>Stops the change when a field can't be used; the answer lists them (<see cref="Refusal"/>).</summary>
    private static readonly AdminError Unusable = new(StatusCodes.Status422UnprocessableEntity, "Some fields can't be used; see errors.");

    private static readonly AdminError NotFound = new(StatusCodes.Status404NotFound, "There's no tab with that id.", Code: "tab.not-found");

    private static IResult Refusal(AdminError error, Dictionary<string, string[]>? errors) =>
        errors is { Count: > 0 } ? ApiBody.Invalid(error.Message, errors) : error.ToProblem();
}
