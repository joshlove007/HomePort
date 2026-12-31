using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>Defaults and validation for tabs, shared by the admin page and the compat routes (docs/spec/api/tabs.md).</summary>
internal static class TabRules
{
    public const int NameLimit = 50;

    /// <summary>
    /// A tab with the defaults a new one gets from the compat routes (docs/spec/api/tabs.md): default group and
    /// category, disabled, iframe, last in order.
    /// </summary>
    public static async Task<Tab> NewAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var groupId = await db.Groups.Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;
        var categoryId = await db.Categories.Where(c => c.IsDefault).Select(c => (int?)c.CategoryId).FirstOrDefaultAsync(cancellationToken) ?? 0;
        var order = await db.Tabs.MaxAsync(t => (int?)t.Order, cancellationToken) ?? 0;
        return new Tab
        {
            Name = string.Empty,
            GroupId = groupId,
            CategoryId = categoryId,
            Enabled = false,
            IsDefault = false,
            Type = TabType.Iframe,
            Order = order + 1,
        };
    }

    /// <summary>A new tab on the admin page: as <see cref="NewAsync"/>, but enabled, so it's in the menu as soon as it's added.</summary>
    public static async Task<Tab> NewForEditorAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var tab = await NewAsync(db, cancellationToken);
        tab.Enabled = true;
        return tab;
    }

    /// <summary>Every rule a complete tab must pass, in the order the compat routes check them.</summary>
    public static async Task<AdminError?> ValidateAsync(HomePortDb db, Tab tab, CancellationToken cancellationToken) =>
        await CheckNameAsync(db, tab.Name, tab.Id, cancellationToken)
        ?? CheckUrls(tab)
        ?? CheckImage(tab.Image)
        ?? CheckRange(tab);

    /// <summary>Required, at most 50 characters and unique ignoring case. <paramref name="tabId"/> is the tab being edited (0 for a new one).</summary>
    public static async Task<AdminError?> CheckNameAsync(HomePortDb db, string? name, int tabId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return AdminError.NotSupplied("Tab name");
        }

        if (name.Length > NameLimit)
        {
            return AdminError.OverLimit(NameLimit);
        }

        // The column is NOCASE, so this compares without regard to case.
        return await db.Tabs.AnyAsync(t => t.Name == name && t.Id != tabId, cancellationToken)
            ? new AdminError(StatusCodes.Status409Conflict, $"Tab name: {name} is already taken")
            : null;
    }

    /// <summary>At least one address, and each one a browser can open. A HomePort page's address only names the page.</summary>
    public static AdminError? CheckUrls(Tab tab) =>
        string.IsNullOrWhiteSpace(tab.Url) && string.IsNullOrWhiteSpace(tab.LocalUrl) ? AdminError.NotSupplied("Tab url or url_local")
        : (tab.Type == TabType.Internal ? PageProblem(tab.Url) ?? PageProblem(tab.LocalUrl) : UrlProblem(tab.Url) ?? UrlProblem(tab.LocalUrl)) is { } problem
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, problem)
        : null;

    public const string AddressMessage = "Use a full web address with a valid host name, such as https://plex.example.com, or a path that starts with /";

    public const string ApiMessage = "That address is part of HomePort's API, not a page. Use the address of a page or an app";

    /// <summary>What's wrong with one address, or null (an empty one is fine here).</summary>
    internal static string? UrlProblem(string? url) =>
        string.IsNullOrWhiteSpace(url) ? null
        : !TabUrls.IsAddress(url) ? AddressMessage
        : TabUrls.IsApiPath(url) ? ApiMessage
        : null;

    // A HomePort page's address (api/v2/page/homepage) needs no slash, but it's still http(s) or a path.
    private static string? PageProblem(string? url) => string.IsNullOrWhiteSpace(url) || TabUrls.Safe(url) is not null ? null : AddressMessage;

    public static AdminError? CheckImage(string? image) =>
        string.IsNullOrWhiteSpace(image) ? AdminError.NotSupplied("Tab image") : null;

    /// <summary>The least privileged group must not be more privileged than the most privileged one.</summary>
    public static AdminError? CheckRange(Tab tab) =>
        tab.GroupId < tab.GroupIdMax
            ? new AdminError(StatusCodes.Status409Conflict, "Tab group_id must be greater than or equal to group_id_max")
            : null;

    /// <summary>
    /// A docked tab keeps its address and iframe security: they belong to its Dock pairing, and the tab editor shows them
    /// locked while it's docked (<c>Dock.DockApps.Applies</c>). Both tabs have been through <see cref="NormalizeFrameSecurity"/>.
    /// </summary>
    public static AdminError? CheckDocked(Tab saved, Tab edited, bool docked) =>
        docked && (edited.Url != saved.Url || edited.IframeSecurity != saved.IframeSecurity || edited.IframeSandbox != saved.IframeSandbox ||
                   edited.IframeAllow != saved.IframeAllow || edited.IframeReferrerPolicy != saved.IframeReferrerPolicy)
            ? new AdminError(StatusCodes.Status409Conflict,
                "This tab is docked: its address and iframe security come from Dock. Undock it in the tab editor first.", Code: "tab.docked")
            : null;

    /// <summary>
    /// Shown inside the portal (not in a new window, not the settings link to the admin area), so it can open first:
    /// <c>PortalMenu.DefaultTab</c> only looks at these.
    /// </summary>
    public static bool OpensInPortal(Tab tab) =>
        PortalMenu.KindOf(tab.Type, string.IsNullOrWhiteSpace(tab.Url) ? tab.LocalUrl : tab.Url) is not (TabKind.NewWindow or TabKind.AdminSettings);

    /// <summary>
    /// Cleans up a tab's iframe security before it's saved: a preset HomePort doesn't know is Recommended, and Custom's
    /// lists go through the same token filter as the portal settings.
    /// </summary>
    public static void NormalizeFrameSecurity(Tab tab)
    {
        if (!Enum.IsDefined(tab.IframeSecurity))
        {
            tab.IframeSecurity = IframeSecurity.Recommended;
        }

        tab.IframeSandbox = tab.IframeSandbox is null ? null : string.Join(' ', PortalSettings.Tokens(tab.IframeSandbox));
        tab.IframeAllow = tab.IframeAllow is null ? null : string.Join(' ', PortalSettings.Tokens(tab.IframeAllow));
        tab.IframeReferrerPolicy = FramePolicy.CleanReferrerPolicy(tab.IframeReferrerPolicy);
    }

    /// <summary>
    /// Copies the editor's <paramref name="edited"/> tab onto the tracked <paramref name="existing"/> one and names the
    /// fields that changed, for the audit entry (iframe security and its Custom values included).
    /// </summary>
    public static List<string> ApplyEdit(HomePortDb db, Tab existing, Tab edited)
    {
        NormalizeFrameSecurity(edited);
        var entry = db.Entry(existing);
        entry.CurrentValues.SetValues(edited);
        return [.. entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name)];
    }

    /// <summary>
    /// Only one tab is the default, and only one that opens in the portal: a tab that doesn't loses the flag (the portal
    /// would ignore it) and leaves the others alone; one that does clears it on every other tab.
    /// </summary>
    public static async Task ClearOtherDefaultsAsync(HomePortDb db, Tab tab, CancellationToken cancellationToken)
    {
        if (tab.IsDefault && !OpensInPortal(tab))
        {
            tab.IsDefault = false;
        }

        if (tab.IsDefault)
        {
            await db.Tabs.Where(t => t.Id != tab.Id && t.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsDefault, false), cancellationToken);
        }
    }

    /// <summary>Gives the tabs orders 1, 2, 3... in the sequence given (drag and drop on the admin page).</summary>
    public static async Task ReorderAsync(HomePortDb db, IReadOnlyList<int> tabIds, CancellationToken cancellationToken)
    {
        var tabs = await db.Tabs.Where(t => tabIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);
        for (var i = 0; i < tabIds.Count; i++)
        {
            if (tabs.TryGetValue(tabIds[i], out var tab))
            {
                tab.Order = i + 1;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
