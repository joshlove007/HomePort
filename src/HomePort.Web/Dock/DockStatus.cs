using HomePort.Data;
using HomePort.Web.Homepage.Widgets.Ship;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>
/// Where a page's script reads account status from a docked app (protocol §8.4): the app's origin (for the page's
/// <c>connect-src</c>), the endpoint, and where its sign-in is, for the "Sign in to see status" prompt.
/// </summary>
/// <param name="MfaFixUrl">SHIP's own settings page for its second factor, for when it says it offers none; null for another app.</param>
public sealed record DockStatusSource(string TabName, string Origin, string Url, string SignInUrl, string? MfaFixUrl = null)
{
    /// <summary>Whether this is the SHIP that HomePort follows, at <paramref name="followed"/>.</summary>
    public bool IsFollowed(string? followed) => string.Equals(Origin, followed, StringComparison.Ordinal);

    /// <summary>
    /// What a list calls it. Only the SHIP that HomePort follows, at <paramref name="followed"/>, has the same accounts;
    /// any other app has its own, so its name stays.
    /// </summary>
    public string Title(string? followed) => IsFollowed(followed) ? "Status" : $"Status in {TabName}";
}

internal static class DockStatus
{
    /// <summary>
    /// Whether <paramref name="manifest"/>'s status reads can work with HomePort on <paramref name="host"/>: browsers send
    /// <c>Sec-Fetch-Site</c>, which the app requires, only over https (protocol §8.4), so both sides need it and the same site.
    /// </summary>
    public static bool Possible(DockManifest manifest, Uri host) =>
        manifest.StatusPath is not null && manifest.Origin.StartsWith("https://", StringComparison.Ordinal) &&
        host.Scheme == Uri.UriSchemeHttps && DockSites.SameSite(new Uri(manifest.Origin), host);

    /// <summary>
    /// The status source for <paramref name="group"/>: an https app docked in an enabled tab they can see, granted
    /// <c>status</c>, whose manifest snapshot declares it; otherwise null. One app per origin, so at most one per app.
    /// </summary>
    public static async Task<DockStatusSource?> FindAsync(HomePortDb db, SettingsStore settings, int group, Uri host, CancellationToken cancellationToken, IServiceProvider? services = null)
    {
        var apps = await DockApps.LoadAsync(settings, cancellationToken);
        var granted = apps.Apps.Where(entry => DockRules.Tokens(entry.Value.Grants).Contains("status")).Select(entry => entry.Key).ToList();
        if (granted.Count == 0)
        {
            return null;
        }

        var tabs = await db.Tabs.AsNoTracking().Where(t => t.Enabled && granted.Contains(t.Id)).ToListAsync(cancellationToken);
        foreach (var tab in TabVisibility.Visible(tabs, group).OrderBy(t => t.Id))
        {
            var app = apps.Apps[tab.Id];
            if (DockApps.Applies(tab, app) && DockManifest.FromSnapshot(app.Manifest, app.Origin) is { StatusPath: { } path } manifest &&
                Possible(manifest, host) && (services is null || await DockGate.CurrentAsync(services, app, cancellationToken) is null))
            {
                var signIn = manifest.Links.FirstOrDefault(link => link.Rel == "signin")?.Path ?? manifest.EmbedPath;
                return new DockStatusSource(tab.Name, app.Origin, app.Origin + path, DockRules.Standalone(app.Origin + signIn),
                    manifest.Id == ShipAdmin.DockId ? DockRules.Standalone((app.ManifestBase?.TrimEnd('/') ?? app.Origin) + "/settings/Authenticator") : null);
            }
        }

        return null;
    }
}
