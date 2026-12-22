using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>Organizr-compatible tab routes, docs/spec/api/tabs.md. All need level 1.</summary>
internal static class TabsCompatEndpoints
{
    public static RouteGroupBuilder MapTabsCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/tabs", ListAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapGet("/tabs/{id:int}", GetAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapPost("/tabs", CreateAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapPut("/tabs", ReorderAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapPut("/tabs/{id:int}", UpdateAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapDelete("/tabs/{id:int}", DeleteAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        return api;
    }

    /// <summary>All tabs (URL variables filled in), categories and groups: the payload of GET /tabs and GET /categories.</summary>
    internal static async Task<IResult> ListAsync(HttpContext http, HomePortDb db)
    {
        var cancellationToken = http.RequestAborted;
        var caller = CompatCaller.From(http);
        var user = caller.Id is { } userId ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken) : null;
        var groupName = await db.Groups.Where(g => g.Id == caller.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken);
        var variables = TabUrlContext.For(http, user, groupName);
        var tabs = await db.Tabs.AsNoTracking().OrderBy(t => t.Order).ThenBy(t => t.Id).ToListAsync(cancellationToken);
        var categories = await db.Categories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(cancellationToken);
        return OrganizrResponse.Success(new
        {
            tabs = tabs.Select(t => CompatRows.Tab(t, variables)),
            categories = categories.Select(CompatRows.Category),
            groups = groups.Select(CompatRows.Group),
        });
    }

    private static async Task<IResult> GetAsync(int id, HttpContext http, HomePortDb db)
    {
        var tab = await db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, http.RequestAborted);
        if (tab is null)
        {
            return OrganizrResponse.Error("id not found", StatusCodes.Status404NotFound);
        }

        return CompatCaller.From(http).Meets(tab.GroupId) ? OrganizrResponse.Success(CompatRows.Tab(tab)) : OrganizrResponse.NotAuthorized();
    }

    private static async Task<IResult> CreateAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var tab = await TabRules.NewAsync(db, cancellationToken);
            if (body.Has("id"))
            {
                if (!body.TryInt("id", out var id) || id <= 0)
                {
                    return AdminError.Invalid("id");
                }

                if (await db.Tabs.AnyAsync(t => t.Id == id, cancellationToken))
                {
                    return new AdminError(StatusCodes.Status409Conflict, $"Tab id: {id} is already taken");
                }

                tab.Id = id;
            }

            if ((Apply(body, tab, out _) ?? await TabRules.ValidateAsync(db, tab, cancellationToken)) is { } invalid)
            {
                return invalid;
            }

            await TabRules.ClearOtherDefaultsAsync(db, tab, cancellationToken);
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "tab.create", AdminAudit.Describe("Tab", tab.Id, tab.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        return OrganizrResponse.Success(message: "Tab added");
    }

    private static async Task<IResult> UpdateAsync(int id, HttpContext http, HomePortDb db, TimeProvider time, GateConfig gate)
    {
        var cancellationToken = http.RequestAborted;
        if (!await db.Tabs.AnyAsync(t => t.Id == id, cancellationToken))
        {
            return OrganizrResponse.Error("No tab info found", StatusCodes.Status404NotFound);
        }

        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var gateChanged = false;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            // Read again inside the transaction: the tab may have gone meanwhile.
            var tab = await db.Tabs.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
            if (tab is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "No tab info found");
            }

            var invalid = Apply(body, tab, out var changed)
                ?? (body.Has("name") ? await TabRules.CheckNameAsync(db, tab.Name, tab.Id, cancellationToken) : null)
                ?? (body.Has("url") || body.Has("url_local") ? TabRules.CheckUrls(tab) : null)
                ?? (body.Has("image") ? TabRules.CheckImage(tab.Image) : null)
                ?? TabRules.CheckRange(tab);
            if (invalid is not null)
            {
                return invalid;
            }

            await TabRules.ClearOtherDefaultsAsync(db, tab, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            // A tab with an app address on the gate: removed when it no longer opens "this window", its group kept equal
            // to the tab's, and only an Admin may change either (the same rules as the tab editor).
            (gateChanged, var addressError) = await AppAddresses.SyncFromApiAsync(db, http.RequestServices, CompatCaller.From(http), time, tab);
            if (addressError is not null)
            {
                return addressError;
            }

            AdminAudit.Add(db, CompatCaller.From(http), time, "tab.update", AdminAudit.Describe("Tab", tab.Id, tab.Name, changed));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is null && gateChanged)
        {
            // Saved: the gate must follow even if the caller has gone.
            await gate.ReloadAsync(CancellationToken.None);
        }

        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Tab info updated");
    }

    private static async Task<IResult> ReorderAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var list = (await CompatBody.ReadAsync(http.Request)).ReadOrderList();
        if (list is not { } order)
        {
            return OrganizrResponse.Error("data is empty or not in array", StatusCodes.Status422UnprocessableEntity);
        }

        // The valid elements before a malformed one still apply (the spec), together with their audit entry.
        await ApplyOrderAsync(db, order.Items, CompatCaller.From(http), time, cancellationToken);
        return order.Malformed
            ? OrganizrResponse.Error("data is malformed", StatusCodes.Status422UnprocessableEntity)
            : OrganizrResponse.Success(message: "Tab Order updated");
    }

    /// <summary>Sets the orders and records the change in one transaction: all of it is saved, or none.</summary>
    internal static async Task ApplyOrderAsync(HomePortDb db, IReadOnlyList<(int Id, int Order)> items, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken) =>
        await AdminWrite.RunAsync(db, async () =>
        {
            foreach (var (id, position) in items)
            {
                await db.Tabs.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Order, position), cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "tab.reorder", $"{items.Count} tab(s)");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    private static async Task<IResult> DeleteAsync(int id, HttpContext http, HomePortDb db, SettingsStore settings, TimeProvider time, GateConfig gate)
    {
        var cancellationToken = http.RequestAborted;
        if (!await db.Tabs.AnyAsync(t => t.Id == id, cancellationToken))
        {
            return OrganizrResponse.Error("id not found", StatusCodes.Status404NotFound);
        }

        var gateChanged = false;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var tab = await db.Tabs.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
            if (tab is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "id not found");
            }

            // Its app address on the gate goes with it, which only an Admin may do (as in the tab editor).
            (gateChanged, var refused) = await AppAddresses.RemoveForDeletedTabAsync(db, CompatCaller.From(http), time, tab);
            if (refused is not null)
            {
                return refused;
            }

            db.Tabs.Remove(tab);
            AdminAudit.Add(db, CompatCaller.From(http), time, "tab.delete", AdminAudit.Describe("Tab", tab.Id, tab.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        if (gateChanged)
        {
            // Deleted: the gate must drop the route even if the caller has gone.
            await gate.ReloadAsync(CancellationToken.None);
        }

        await TabFrameHints.ForgetAsync(db, settings, id, cancellationToken);
        await Dock.DockApps.ForgetAsync(db, settings, id, cancellationToken);
        return OrganizrResponse.Success(message: "Tab deleted", statusCode: StatusCodes.Status204NoContent);
    }

    /// <summary>Copies the tab fields that were sent into <paramref name="tab"/>; unknown keys are ignored. Fails only on a bad number.</summary>
    private static AdminError? Apply(CompatBody body, Tab tab, out List<string> changed)
    {
        changed = [];
        body.ReadText("name", changed, value => tab.Name = value ?? string.Empty);
        body.ReadText("url", changed, value => tab.Url = value);
        body.ReadText("url_local", changed, value => tab.LocalUrl = value);
        body.ReadText("image", changed, value => tab.Image = value);
        body.ReadText("ping_url", changed, value => tab.PingUrl = value);
        body.ReadFlag("default", changed, value => tab.IsDefault = value);
        body.ReadFlag("enabled", changed, value => tab.Enabled = value);
        body.ReadFlag("add_to_admin", changed, value => tab.AddToAdmin = value);
        body.ReadFlag("splash", changed, value => tab.Splash = value);
        body.ReadFlag("ping", changed, value => tab.Ping = value);
        body.ReadFlag("preload", changed, value => tab.Preload = value);
        return body.ReadInt("order", changed, value => tab.Order = value)
            ?? body.ReadInt("category_id", changed, value => tab.CategoryId = value)
            ?? body.ReadInt("group_id", changed, value => tab.GroupId = value, 0, GroupLevels.Max)
            ?? body.ReadInt("group_id_max", changed, value => tab.GroupIdMax = value, 0, GroupLevels.Max)
            // Organizr's UI treats an unexplained type 3 like a new-window tab.
            ?? body.ReadInt("type", changed, value => tab.Type = value == 3 ? TabType.NewWindow : (TabType)value, 0, 3)
            ?? body.ReadInt("timeout", changed, value => tab.Timeout = (TabTimeout)value, 0, (int)TabTimeout.Reload)
            ?? body.ReadInt("timeout_ms", changed, value => tab.TimeoutMs = value, 0);
    }
}
