using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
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

    /// <summary>The tabs the caller may see (URL variables filled in), categories and groups: the payload of GET /tabs and GET /categories.</summary>
    internal static async Task<IResult> ListAsync(HttpContext http, HomePortDb db)
    {
        var cancellationToken = http.RequestAborted;
        var variables = await TabUrlVariables.ForAsync(http, db, cancellationToken);
        var groupId = CurrentUser.From(http).GroupId;
        var tabs = (await db.Tabs.AsNoTracking().OrderBy(t => t.Order).ThenBy(t => t.Id).ToListAsync(cancellationToken))
            .Where(t => IsVisible(t, groupId));
        var categories = await db.Categories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(cancellationToken);
        return OrganizrResponse.Success(new
        {
            tabs = tabs.Select(t => CompatRows.Tab(t, variables)),
            categories = categories.Select(CompatRows.Category),
            groups = groups.Select(CompatRows.Group),
        });
    }

    /// <summary>The visibility rule from docs/spec/api/tabs.md: enabled, and in the group range or added for admins.</summary>
    internal static bool IsVisible(Tab tab, int groupId) =>
        tab.Enabled &&
        ((tab.GroupIdMax <= groupId && groupId <= tab.GroupId) || (groupId <= GroupLevels.CoAdmin && tab.AddToAdmin));

    private static async Task<IResult> GetAsync(int id, HttpContext http, HomePortDb db)
    {
        var tab = await db.Tabs.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, http.RequestAborted);
        if (tab is null)
        {
            return OrganizrResponse.Error("id not found", StatusCodes.Status404NotFound);
        }

        return CurrentUser.From(http).Meets(tab.GroupId) ? OrganizrResponse.Success(CompatRows.Tab(tab)) : OrganizrResponse.NotAuthorized();
    }

    private static async Task<IResult> CreateAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var tab = await TabRules.NewAsync(db, cancellationToken);
        if (body.Has("id"))
        {
            if (!body.TryInt("id", out var id) || id <= 0)
            {
                return AdminError.Invalid("id").ToCompatResult();
            }

            if (await db.Tabs.AnyAsync(t => t.Id == id, cancellationToken))
            {
                return OrganizrResponse.Error($"Tab id: {id} is already taken", StatusCodes.Status409Conflict);
            }

            tab.Id = id;
        }

        var error = Apply(body, tab, out _) ?? await TabRules.ValidateAsync(db, tab, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        await TabRules.ClearOtherDefaultsAsync(db, tab, cancellationToken);
        db.Tabs.Add(tab);
        await db.SaveChangesAsync(cancellationToken);
        AdminAudit.Add(db, CurrentUser.From(http), time, "tab.create", AdminAudit.Describe("Tab", tab.Id, tab.Name));
        await db.SaveChangesAsync(cancellationToken);
        return OrganizrResponse.Success(message: "Tab added");
    }

    private static async Task<IResult> UpdateAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var tab = await db.Tabs.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (tab is null)
        {
            return OrganizrResponse.Error("No tab info found", StatusCodes.Status404NotFound);
        }

        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var error = Apply(body, tab, out var changed)
            ?? (body.Has("name") ? await TabRules.CheckNameAsync(db, tab.Name, tab.Id, cancellationToken) : null)
            ?? (body.Has("url") || body.Has("url_local") ? TabRules.CheckUrls(tab) : null)
            ?? (body.Has("image") ? TabRules.CheckImage(tab.Image) : null)
            ?? TabRules.CheckRange(tab);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        await TabRules.ClearOtherDefaultsAsync(db, tab, cancellationToken);
        AdminAudit.Add(db, CurrentUser.From(http), time, "tab.update", AdminAudit.Describe("Tab", tab.Id, tab.Name, changed));
        await db.SaveChangesAsync(cancellationToken);
        return OrganizrResponse.Success(message: "Tab info updated");
    }

    private static async Task<IResult> ReorderAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var list = (await CompatBody.ReadAsync(http.Request)).ReadOrderList();
        if (list is not { } order)
        {
            return OrganizrResponse.Error("data is empty or not in array", StatusCodes.Status422UnprocessableEntity);
        }

        foreach (var (id, position) in order.Items)
        {
            await db.Tabs.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Order, position), cancellationToken);
        }

        AdminAudit.Add(db, CurrentUser.From(http), time, "tab.reorder", $"{order.Items.Count} tab(s)");
        await db.SaveChangesAsync(cancellationToken);
        return order.Malformed
            ? OrganizrResponse.Error("data is malformed", StatusCodes.Status422UnprocessableEntity)
            : OrganizrResponse.Success(message: "Tab Order updated");
    }

    private static async Task<IResult> DeleteAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var tab = await db.Tabs.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (tab is null)
        {
            return OrganizrResponse.Error("id not found", StatusCodes.Status404NotFound);
        }

        db.Tabs.Remove(tab);
        AdminAudit.Add(db, CurrentUser.From(http), time, "tab.delete", AdminAudit.Describe("Tab", tab.Id, tab.Name));
        await db.SaveChangesAsync(cancellationToken);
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
