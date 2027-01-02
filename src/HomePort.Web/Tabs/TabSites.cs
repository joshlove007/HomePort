using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// The sites tabs lead to (scheme, host and port, because on a home server every port is another app). Whoever makes a tab
/// lead to one that no tab or gated app has yet confirms it's them first (docs/sso.md "What else asks for it").
/// </summary>
internal static class TabSites
{
    // A German sharp s, a final sigma and joiners: browsers keep them in a name, where .NET reads another name.
    private static readonly char[] ReadTwoWays = ['ß', 'ẞ', 'ς', '\u200c', '\u200d'];

    /// <summary>The addresses that <paramref name="edited"/> has and <paramref name="before"/> (null for a new tab) didn't.</summary>
    public static List<string> Changed(Tab edited, Tab? before = null) => Changed(edited, before?.Url, before?.LocalUrl);

    /// <summary>As <see cref="Changed(Tab, Tab?)"/>, for a tab that was edited in place.</summary>
    public static List<string> Changed(Tab edited, string? url, string? localUrl)
    {
        var changed = new List<string>();
        if (!string.IsNullOrWhiteSpace(edited.Url) && edited.Url != url)
        {
            changed.Add(edited.Url);
        }

        if (!string.IsNullOrWhiteSpace(edited.LocalUrl) && edited.LocalUrl != localUrl)
        {
            changed.Add(edited.LocalUrl);
        }

        return changed;
    }

    /// <summary>
    /// Checks new addresses of tabs before they're saved: none with a user name in it, and <paramref name="confirm"/> when one
    /// leads to a new site. Tokens that may write tabs aren't asked (<see cref="AdminCall.ConfirmAsync(CancellationToken)"/>).
    /// </summary>
    public static async Task<AdminError?> CheckAsync(
        HomePortDb db, HomePortOptions options, IReadOnlyList<string> addresses, Func<CancellationToken, Task<AdminError?>> confirm, CancellationToken cancellationToken) =>
        addresses.Any(HasUserName) ? new AdminError(StatusCodes.Status422UnprocessableEntity, UserNameMessage)
        : (await NewAsync(db, options, addresses, cancellationToken)).Count > 0 ? await confirm(cancellationToken)
        : null;

    public const string UserNameMessage = "Leave the user name out of the address (what's before the @)";

    /// <summary>
    /// The sites among <paramref name="addresses"/> that no saved tab, gated app or HomePort itself is on. An address whose site
    /// depends on who opens it, or can't be told, is always new, and named as it is.
    /// </summary>
    public static async Task<List<string>> NewAsync(HomePortDb db, HomePortOptions options, IReadOnlyList<string> addresses, CancellationToken cancellationToken)
    {
        var sites = addresses.Select(address => (Address: address, Site: TabUrls.SiteOf(address))).Where(entry => entry.Site is not null).ToList();
        if (sites.Count == 0)
        {
            return [];
        }

        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tab in await db.Tabs.AsNoTracking().Select(t => new { t.Url, t.LocalUrl }).ToListAsync(cancellationToken))
        {
            known.Add(TabUrls.SiteOf(tab.Url) ?? string.Empty);
            known.Add(TabUrls.SiteOf(tab.LocalUrl) ?? string.Empty);
        }

        if (Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal))
        {
            known.Add(TabUrls.SiteOf(portal.AbsoluteUri) ?? string.Empty);
            var apps = await AppsAtAsync(db, portal, cancellationToken);
            foreach (var host in await db.GatedApps.AsNoTracking().Where(a => a.PathPrefix == null).Select(a => a.Host).ToListAsync(cancellationToken))
            {
                known.Add(TabUrls.SiteOf(AppAddresses.HostAddress(apps, host)) ?? string.Empty);
            }
        }

        return [.. sites.Where(entry => entry.Site == TabUrls.AnySite || !known.Contains(entry.Site!))
            .Select(entry => entry.Site == TabUrls.AnySite ? entry.Address.Trim() : entry.Site!).Distinct(StringComparer.Ordinal)];
    }

    private static async Task<Uri> AppsAtAsync(HomePortDb db, Uri portal, CancellationToken cancellationToken)
    {
        try
        {
            return (await new SettingsStore(db, TimeProvider.System).GetAsync<Gate.GateSettings>(Gate.GateSettings.Section, cancellationToken)).AppsAt(portal);
        }
        catch (System.Text.Json.JsonException)
        {
            // Settings that can't be read: nothing is served either, and more addresses than usual only mean more questions.
            return portal;
        }
    }

    /// <summary>Whether the address signs in with a name (<c>https://name@host</c>), which also makes it look like another site.</summary>
    public static bool HasUserName(string? address) => TabUrls.Authority(address)?.Contains('@', StringComparison.Ordinal) == true;

    internal static bool IsReadTwoWays(string authority) => authority.IndexOfAny(ReadTwoWays) >= 0;
}
