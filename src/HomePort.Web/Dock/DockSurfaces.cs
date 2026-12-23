using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Dock;

/// <summary>
/// A surface HomePort shows on one of its own pages (protocol §8.3): the docked app's small page, framed like its tab,
/// in a HomePort card. <see cref="Grants"/> are the capabilities that apply in a surface frame.
/// </summary>
public sealed record DockSurfaceView(string Name, string TabName, string Origin, string Src, int MinHeight, string? Sandbox, string? Allow, string? ReferrerPolicy, string Grants);

internal static class DockSurfaces
{
    /// <summary>
    /// The <paramref name="surface"/> of the app docked in a tab <paramref name="group"/> can open, when the pairing
    /// granted it (and the <c>surfaces</c> capability) and the manifest snapshot still has it; otherwise null. HomePort
    /// docks one app per origin, so the first such tab is the only one.
    /// </summary>
    public static async Task<DockSurfaceView?> FindAsync(HomePortDb db, SettingsStore settings, int group, string surface, CancellationToken cancellationToken, IServiceProvider? services = null)
    {
        var apps = await DockApps.LoadAsync(settings, cancellationToken);
        var granted = apps.Apps.Where(entry => DockRules.Tokens(entry.Value.Surfaces).Contains(surface) && DockRules.Tokens(entry.Value.Grants).Contains("surfaces"))
            .Select(entry => entry.Key).ToList();
        if (granted.Count == 0)
        {
            return null;
        }

        var tabs = await db.Tabs.AsNoTracking().Where(t => t.Enabled && granted.Contains(t.Id)).ToListAsync(cancellationToken);
        foreach (var tab in TabVisibility.Visible(tabs, group).OrderBy(t => t.Id))
        {
            var app = apps.Apps[tab.Id];
            if (!DockApps.Applies(tab, app) || DockManifest.FromSnapshot(app.Manifest, app.Origin) is not { } manifest ||
                manifest.Surfaces.FirstOrDefault(s => s.Name == surface) is not { } declared ||
                (services is not null && await DockGate.CurrentAsync(services, app, cancellationToken) is not null))
            {
                continue;
            }

            var docked = new DockedTab(app, manifest);
            var grants = DockRules.Join(DockGrants.SurfaceCapabilities.Where(docked.Grants.Contains));
            var frame = docked.Frame;
            return new DockSurfaceView(surface, tab.Name, app.Origin, app.Origin + declared.Path, declared.MinHeight, frame.Sandbox, frame.AllowAttribute, frame.ReferrerPolicy, grants);
        }

        return null;
    }

    /// <summary>
    /// The <c>subject</c> of an <c>admin.user</c> surface (protocol §6, §8.1): the account's <c>objectGUID</c>, lower case in
    /// .NET's byte order, only when HomePort's directory is Active Directory. An OpenLDAP <c>entryUUID</c> isn't one.
    /// </summary>
    public static async Task<string?> SubjectAsync(SettingsStore settings, Guid? directoryObjectId, CancellationToken cancellationToken)
    {
        if (directoryObjectId is not { } id || id == Guid.Empty)
        {
            return null;
        }

        var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        return ldap.DirectoryType == "activeDirectory" ? id.ToString("D") : null;
    }
}
