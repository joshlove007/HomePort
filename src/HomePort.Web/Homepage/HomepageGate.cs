using HomePort.Data;
using HomePort.Web.Compat;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <summary>An extra check for a sub-block with its own switch and group (Plex's now playing, recently added...).</summary>
internal sealed record HomepageGateRule(string EnabledKey, bool Enabled, int GroupId);

/// <summary>Why the gate said no: Organizr's status and message.</summary>
internal sealed record HomepageGateFailure(int Status, string Message)
{
    /// <summary>The Organizr envelope, <c>data: null</c>.</summary>
    public IResult ToCompatResult() => OrganizrResponse.Error(Message, Status);
}

/// <summary>
/// The homepage item gate (docs/spec/api/homepage.md): the item must be on (409 <c>"&lt;key&gt; module is not
/// enabled"</c>), the caller must meet its group (401 <c>"User not approved to view this homepage item"</c>), and the
/// widget must be set up (422 <c>"&lt;key&gt; was not supplied"</c>), checked in that order. The same gate decides
/// whether a card is shown. A widget's item is its first row by order, then id.
/// </summary>
internal static class HomepageGate
{
    public const string NotApprovedMessage = "User not approved to view this homepage item";

    /// <summary>The gate for an Organizr-compatible route: the caller's level is resolved as the compat routes do.</summary>
    public static Task<(HomepageWidgetContext? Context, HomepageGateFailure? Failure)> CheckCompatAsync(
        HttpContext http, string type, IReadOnlyList<HomepageGateRule>? rules = null) =>
        CheckAsync(http, Widget(http, type), CompatAccess.GroupOf(http), rules);

    /// <summary><see cref="CheckCompatAsync(HttpContext, string, IReadOnlyList{HomepageGateRule}?)"/> with sub-block rules from the request's snapshot.</summary>
    public static Task<(HomepageWidgetContext? Context, HomepageGateFailure? Failure)> CheckCompatAsync(
        HttpContext http, string type, Func<HomepageWidgetContext, Task<IReadOnlyList<HomepageGateRule>>> rules) =>
        CheckAsync(http, Widget(http, type), CompatAccess.GroupOf(http), rules);

    /// <summary>The gate for <paramref name="widget"/>; on success the context its hooks run with.</summary>
    public static Task<(HomepageWidgetContext? Context, HomepageGateFailure? Failure)> CheckAsync(
        HttpContext http, HomepageWidgetInfo widget, int callerGroupId, IReadOnlyList<HomepageGateRule>? rules = null) =>
        CheckAsync(http, widget, callerGroupId, _ => Task.FromResult(rules ?? []));

    /// <summary>
    /// The gate for <paramref name="widget"/>, with sub-block rules worked out from the request's context (typically from
    /// <see cref="HomepageWidgetContext.SnapshotAsync"/>). The item, the rules and the setup check are read in one
    /// <see cref="SettingsSnapshot"/>, so what a widget reads through its context's snapshot is what the gate checked.
    /// </summary>
    public static async Task<(HomepageWidgetContext? Context, HomepageGateFailure? Failure)> CheckAsync(
        HttpContext http, HomepageWidgetInfo widget, int callerGroupId, Func<HomepageWidgetContext, Task<IReadOnlyList<HomepageGateRule>>> rules)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        return await SettingsSnapshot.ReadAsync(db, async () =>
        {
            var item = await FindItemAsync(db, widget.Type, http.RequestAborted);
            // Front door only, or a homepage nobody uses: every item answers as switched off (its settings are kept).
            var settings = new SettingsStore(db, http.RequestServices.GetRequiredService<TimeProvider>());
            if (item is not { Enabled: true } || await PortalMode.IsFrontDoorAsync(settings, http.RequestAborted) ||
                await HomepageTab.IsOffAsync(db, settings, http.RequestAborted))
            {
                return (null, Disabled(widget.EnabledKey));
            }

            // In the same snapshot, so it's the fingerprint of what the load is about to use.
            if (WidgetPrints.WantedBy(http, widget.Type) is { Print: null } wanted)
            {
                wanted.Print = await http.RequestServices.GetRequiredService<WidgetPrints>().ReadAsync(db, widget.Type, http.RequestAborted);
            }

            var context = new HomepageWidgetContext(http, item, widget.SettingsSection, callerGroupId);
            if (Check(item, widget.EnabledKey, callerGroupId, await rules(context)) is { } failure)
            {
                return (null, failure);
            }

            return await widget.Create().MissingSettingAsync(context) is { } missing
                ? ((HomepageWidgetContext?)null, new HomepageGateFailure(StatusCodes.Status422UnprocessableEntity, $"{missing} was not supplied"))
                : (context, (HomepageGateFailure?)null);
        }, http.RequestAborted);
    }

    /// <summary>The enabled and group checks, all switches first, then all groups, as Organizr runs them.</summary>
    internal static HomepageGateFailure? Check(HomepageItem? item, string enabledKey, int callerGroupId, IReadOnlyList<HomepageGateRule>? rules = null)
    {
        rules ??= [];
        if (item is not { Enabled: true })
        {
            return Disabled(enabledKey);
        }

        if (rules.FirstOrDefault(rule => !rule.Enabled) is { } off)
        {
            return Disabled(off.EnabledKey);
        }

        return GroupLevels.Allows(callerGroupId, item.RequiredGroupId) && rules.All(rule => GroupLevels.Allows(callerGroupId, rule.GroupId))
            ? null
            : new HomepageGateFailure(StatusCodes.Status401Unauthorized, NotApprovedMessage);
    }

    public static Task<HomepageItem?> FindItemAsync(HomePortDb db, string type, CancellationToken cancellationToken) =>
        db.HomepageItems.AsNoTracking()
            .Where(item => item.Type == type)
            .OrderBy(item => item.Order).ThenBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private static HomepageGateFailure Disabled(string key) => new(StatusCodes.Status409Conflict, $"{key} module is not enabled");

    private static HomepageWidgetInfo Widget(HttpContext http, string type) =>
        http.RequestServices.GetRequiredService<HomepageWidgets>().Find(type)
        ?? throw new InvalidOperationException($"No homepage widget '{type}'.");
}
