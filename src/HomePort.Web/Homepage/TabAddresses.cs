using System.Net;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Dock;
using HomePort.Web.Gate.Proxy;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage;

/// <param name="Tab">The tab's name.</param>
/// <param name="Address">Where HomePort's server can reach the app.</param>
/// <param name="Public">It's the address people open from anywhere, which may want a sign-in the widget can't do.</param>
internal sealed record TabAddress(string Tab, string Address, bool Public);

/// <summary>
/// The address a widget's settings page can take over from the app's tab: where the gate really sends it, the tab's local
/// address, or else its public one. Shows admins what's in the tab and gate editors already; saves nothing.
/// </summary>
internal static class TabAddresses
{
    private const int MaxOffers = 3;

    private static readonly string[] LocalEndings = [".local", ".lan", ".home.arpa", ".internal", ".localhost"];

    /// <param name="app">The app's name, such as <c>Sonarr</c>.</param>
    /// <param name="page">What comes after the app's address, such as <c>api/v1/checks/</c>.</param>
    public static async Task<IReadOnlyList<TabAddress>> ForAsync(HomePortDb db, string app, string? page = null, CancellationToken cancellationToken = default)
    {
        var tabs = await db.Tabs.AsNoTracking().Where(t => t.Type != TabType.Internal).OrderBy(t => t.Order).ThenBy(t => t.Id).ToListAsync(cancellationToken);
        var gated = await db.GatedApps.AsNoTracking().ToListAsync(cancellationToken);
        return For(tabs, gated, app, page);
    }

    internal static IReadOnlyList<TabAddress> For(IEnumerable<Tab> tabs, IReadOnlyList<GatedApp> gated, string app, string? page = null)
    {
        var name = Plain(app);
        return [.. tabs.Select(tab => (Tab: tab, Rank: Rank(tab, app, name))).Where(t => t.Rank > 0).OrderBy(t => t.Rank)
            .Select(t => Address(t.Tab, gated, name) is var (address, isPublic) ? new TabAddress(t.Tab.Name, address + page, isPublic) : null)
            .OfType<TabAddress>().DistinctBy(t => t.Address, StringComparer.OrdinalIgnoreCase).Take(MaxOffers)];
    }

    // 1 named after the app, 2 its icon or address is, 3 the name has the app's in it, 0 another app's tab.
    private static int Rank(Tab tab, string app, string name) =>
        Plain(tab.Name) == name ? 1
        : Plain(Path.GetFileNameWithoutExtension(tab.Image ?? string.Empty)) == name || Hosts(tab).Any(host => Plain(host) == name) ? 2
        : $" {Words(tab.Name)} ".Contains($" {Words(app)} ", StringComparison.Ordinal) ? 3 : 0;

    private static IEnumerable<string> Hosts(Tab tab) =>
        new[] { tab.Url, tab.LocalUrl }.Select(url => Http(url) is { HostNameType: UriHostNameType.Dns } uri ? uri.Host.Split('.')[0] : string.Empty);

    private static (string Address, bool Public)? Address(Tab tab, IReadOnlyList<GatedApp> gated, string name)
    {
        if ((gated.FirstOrDefault(a => a.TabId == tab.Id) ?? gated.FirstOrDefault(a => AppAddresses.PointsAt(tab.Url?.Trim(), a))) is { } app && Base(app.BackendUrl, name, whole: true) is { } backend)
        {
            return (backend, false);
        }

        if (Base(tab.LocalUrl, name) is { } local)
        {
            return (local, false);
        }

        return Base(tab.Url, name) is { } url ? (url, !IsLocal(new Uri(url))) : null;
    }

    // A tab opens a page of the app (/web/index.html, /admin). What's left is the app's own address, with the base path it's
    // usually given: its name. The gate's address is the app's already.
    private static string? Base(string? url, string name, bool whole = false)
    {
        if (Http(url) is not { } uri)
        {
            return null;
        }

        var first = uri.AbsolutePath.Trim('/').Split('/')[0];
        var path = whole ? uri.AbsolutePath : Plain(first) == name ? $"/{first}/" : "/";
        var address = uri.GetLeftPart(UriPartial.Authority) + path.TrimEnd('/') + "/";
        return IntegrationServer.TryNormalize(address, out _) ? address : null;
    }

    // An address with a user name or password in it isn't taken over: it would show in the field.
    private static Uri? Http(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? uri : null;

    private static bool IsLocal(Uri uri) =>
        IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip)
            ? IPAddress.IsLoopback(ip) || DockFetch.IsPrivate(ip)
            : !uri.Host.Contains('.') || LocalEndings.Any(end => uri.Host.EndsWith(end, StringComparison.OrdinalIgnoreCase));

    private static string Plain(string text) => string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static string Words(string text) =>
        string.Join(' ', string.Concat(text.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ')).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
