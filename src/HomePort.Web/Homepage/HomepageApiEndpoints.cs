using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <summary>
/// <c>/api/admin/v1/homepage</c>: the widgets as <i>Admin &gt; Homepage</i> shows them, read with <c>read</c> and changed
/// with <c>config:apply</c> through <see cref="HomepageRules"/>, audited with the call's Via. As for tabs, showing a
/// widget to someone who couldn't see it before (switching it on, or a wider group) is High risk for a token.
/// </summary>
internal static class HomepageApiEndpoints
{
    /// <summary>What a change can set, and what the ETag covers.</summary>
    internal sealed record WidgetState(bool Enabled, int Group, int? RefreshSeconds);

    /// <summary>
    /// A widget: <c>group</c> is who sees it (that group and more privileged ones; 998 anyone signed in, 999 everyone),
    /// <c>order</c> its place on the homepage, <c>refreshSeconds</c> null for the widget's default. <c>installed</c> is false
    /// for an item whose widget this version doesn't have.
    /// </summary>
    internal sealed record WidgetView(string Type, string Title, bool Installed, bool Enabled, int Group, int Order, int? RefreshSeconds, string Status)
    {
        [JsonIgnore]
        public string ETag => ETags.For(new WidgetState(Enabled, Group, RefreshSeconds));
    }

    internal sealed record WidgetList(IReadOnlyList<WidgetView> Items);

    internal sealed class WidgetBody
    {
        public bool? Enabled { get; set; }

        public JsonElement? Group { get; set; }

        public int? RefreshSeconds { get; set; }
    }

    internal sealed class OrderBody
    {
        public List<string>? Types { get; set; }
    }

    public static void MapHomepageAdminApi(this RouteGroupBuilder api)
    {
        var homepage = api.MapGroup("/homepage").WithTags("Homepage");

        homepage.MapGet("/widgets", ListAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("homepage.widgets.list")
            .WithSummary("Every widget in homepage order: on or off, who sees it, refresh and status")
            .Produces<WidgetList>();

        homepage.MapGet("/widgets/{type}", GetAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("homepage.widgets.get")
            .WithSummary("One widget, with its ETag")
            .Produces<WidgetView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        homepage.MapPut("/widgets/{type}", PutAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("homepage.widgets.update")
            .WithSummary("Switch a widget on or off, choose who sees it or how often it refreshes; takes If-Match")
            .Accepts<WidgetBody>("application/json")
            .Produces<WidgetView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        homepage.MapPut("/order", PutOrderAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("homepage.order.update")
            .WithSummary("Put the widgets in this order, by type; the others keep their places after them")
            .Accepts<OrderBody>("application/json")
            .Produces<WidgetList>()
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> ListAsync(AdminCall call, HttpContext http) =>
        TypedResults.Ok(new WidgetList(await ViewsAsync(call, http)));

    private static async Task<IResult> GetAsync(AdminCall call, string type, HttpContext http)
    {
        if (Installed(call, type) is not { } widget)
        {
            return NotFound.ToProblem();
        }

        var view = (await ViewsAsync(call, http, widget)).Single();
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> PutAsync(
        AdminCall call, string type, HttpContext http, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        if (Installed(call, type) is not { } widget)
        {
            return NotFound.ToProblem();
        }

        var (body, sent, problem) = await ApiBody.ReadAsync<WidgetBody>(http.Request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        var errors = new Dictionary<string, string[]>();
        if (sent.Contains("enabled") && body.Enabled is null)
        {
            errors["enabled"] = ["enabled is true or false."];
        }

        int? group = null;
        if (sent.Contains("group") && (body.Group is not { } element || (group = await GroupAsync(call.Db, element, cancellationToken)) is null))
        {
            errors["group"] = ["group is a group's level or name, \"anyone signed in\" (998) or \"everyone\" (999)."];
        }

        if (errors.Count > 0)
        {
            return ApiBody.Invalid("Some fields can't be used; see errors.", errors);
        }

        var db = call.Db;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var before = await StateAsync(call, widget, cancellationToken);
            if (ETags.Mismatch(ETags.For(before), ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            var enabled = body.Enabled ?? before.Enabled;
            var groupId = group ?? before.Group;
            if (enabled && (!before.Enabled || groupId > before.Group) &&
                call.HighRisk("Showing a widget to more people", "That's High risk: it needs a token with admin:high, or a person on the Homepage page.") is { } high)
            {
                return high;
            }

            if ((enabled, groupId) != (before.Enabled, before.Group))
            {
                if (await HomepageRules.SaveItemAsync(db, widget, enabled, groupId, cancellationToken) is { } refused)
                {
                    return refused;
                }

                AdminAudit.Add(call, "homepage.update", $"Homepage widget '{widget.Type}': enabled {enabled}, group {groupId}");
            }

            if (sent.Contains("refreshSeconds") && body.RefreshSeconds != before.RefreshSeconds)
            {
                if (await HomepageRules.SetRefreshAsync(new SettingsStore(db, call.Time), widget, body.RefreshSeconds, cancellationToken) is { } refused)
                {
                    return refused;
                }

                AdminAudit.Add(call, "homepage.update", $"Homepage widget '{widget.Type}': refresh");
            }

            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = (await ViewsAsync(call, http, widget)).Single();
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> PutOrderAsync(AdminCall call, HttpContext http, CancellationToken cancellationToken)
    {
        var (body, _, problem) = await ApiBody.ReadAsync<OrderBody>(http.Request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (body.Types is not { Count: > 0 } types || types.Any(string.IsNullOrWhiteSpace))
        {
            return ApiBody.Invalid("Send { \"types\": [...] }: widget types in the order they go on the homepage.");
        }

        var widgets = call.Services.GetRequiredService<HomepageWidgets>();
        // Widgets by their own spelling; items whose widget this version doesn't have, as they're stored.
        var ordered = types.Select(type => widgets.Find(type.Trim())?.Type ?? type.Trim()).ToList();
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            await HomepageRules.ReorderAsync(call.Db, widgets, ordered, cancellationToken);
            AdminAudit.Add(call, "homepage.reorder", $"{ordered.Count} widget(s)");
            await call.Db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToProblem() ?? TypedResults.Ok(new WidgetList(await ViewsAsync(call, http)));
    }

    /// <summary>The widgets (or just <paramref name="only"/>) as the Homepage page reads them, in homepage order.</summary>
    private static async Task<List<WidgetView>> ViewsAsync(AdminCall call, HttpContext http, HomepageWidgetInfo? only = null)
    {
        var widgets = call.Services.GetRequiredService<HomepageWidgets>();
        var caller = http.User;
        if (call.IsToken && call.Caller.Id is { } owner)
        {
            caller = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(HomePortClaims.UserId, owner.ToString(CultureInfo.InvariantCulture)),
                new Claim(HomePortClaims.GroupId, call.Caller.GroupId.ToString(CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, call.Caller.Username ?? string.Empty),
            ], "admin-api-token-owner"));
        }

        var rows = await HomepageWidgetRows.LoadAsync(call.Services, widgets, caller);
        // Saved places come first, as on the homepage. Widgets without an item are off and keep their default order after them.
        var ordered = rows.OrderBy(row => row.Item is null).ThenBy(row => row.Order).ThenBy(row => row.Item?.Id ?? int.MaxValue);
        return [.. ordered.Select((row, index) => new WidgetView(row.Type, row.Title, row.Widget is not null, row.Enabled, row.GroupId,
            index + 1, row.RefreshSeconds, StatusName(row))).Where(row => only is null || row.Type == only.Type)];
    }

    /// <summary>What <paramref name="widget"/> is set to now, read as <see cref="HomepageWidgetRows.LoadAsync"/> reads it.</summary>
    private static async Task<WidgetState> StateAsync(AdminCall call, HomepageWidgetInfo widget, CancellationToken cancellationToken)
    {
        var item = await call.Db.HomepageItems.AsNoTracking().Where(i => i.Type == widget.Type)
            .OrderBy(i => i.Order).ThenBy(i => i.Id).FirstOrDefaultAsync(cancellationToken);
        var section = await new SettingsStore(call.Db, call.Time).GetAsync<Dictionary<string, JsonNode?>>(widget.SettingsSection, cancellationToken);
        var refreshMs = HomepageCards.ConfiguredMs(section.GetValueOrDefault(widget.Attribute.RefreshSetting));
        return new WidgetState(item?.Enabled ?? false, item?.RequiredGroupId ?? widget.Attribute.DefaultGroupId, refreshMs / 1000);
    }

    private static HomepageWidgetInfo? Installed(AdminCall call, string type) =>
        call.Services.GetRequiredService<HomepageWidgets>().Find(type);

    /// <summary>A group's level or name (ASCII case ignored, as names are unique), or who-sees-it's two wider choices.</summary>
    private static async Task<int?> GroupAsync(HomePortDb db, JsonElement value, CancellationToken cancellationToken)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetInt32(out var number) ? number : null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        // A stored group comes first: one may be called what the two wider choices are.
        var name = value.GetString()!.Trim();
        var groups = await db.Groups.AsNoTracking().Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken);
        return groups.Where(g => UserRules.SameIdentifier(g.Name, name)).Select(g => (int?)g.Id).FirstOrDefault()
            ?? (UserRules.SameIdentifier(name, "anyone signed in") ? GroupLevels.AnySignedIn
                : UserRules.SameIdentifier(name, "everyone") ? GroupLevels.Guest
                : null);
    }

    private static string StatusName(WidgetRow row) => row.Status switch
    {
        AdminStatus.Off => "off",
        AdminStatus.NeedsSetup => "needs-setup",
        AdminStatus.Problem => "problem",
        _ when row.Unchecked => "not-checked",
        _ => "ok",
    };

    private static readonly AdminError NotFound = new(StatusCodes.Status404NotFound, "There's no widget of that type.", Code: "homepage.widget-not-found");
}
