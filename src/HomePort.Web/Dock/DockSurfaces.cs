using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Net;

namespace HomePort.Web.Dock;

/// <summary>
/// A surface HomePort shows on one of its own pages (protocol §8.3): the docked app's small page, framed like its tab,
/// in a HomePort card. <see cref="Grants"/> are the capabilities that apply in a surface frame.
/// </summary>
public sealed record DockSurfaceView(string Name, string TabName, string Origin, string Src, int MinHeight, string? Sandbox, string? Allow, string? ReferrerPolicy, string Grants)
{
    public IReadOnlyList<string> Subjects { get; init; } = [];

    /// <summary>The app's tab.</summary>
    public int TabId { get; init; }

    /// <summary>Which pairing with the app this is: another one after it's paired again.</summary>
    public string? Pairing { get; init; }

    /// <summary>Whoever looks is an Admin, so they can pair the app again when it no longer knows HomePort.</summary>
    public bool CanPair { get; init; }
}

internal static class DockSurfaces
{
    /// <summary>
    /// The <paramref name="surface"/> of the app docked in a tab <paramref name="group"/> can open, when the pairing
    /// granted it (and the <c>surfaces</c> capability) and the manifest snapshot still has it; otherwise null. HomePort
    /// docks one app per origin, so the first such tab is the only one. With <paramref name="origin"/>, only that app's.
    /// </summary>
    public static async Task<DockSurfaceView?> FindAsync(HomePortDb db, SettingsStore settings, int group, string surface, CancellationToken cancellationToken, IServiceProvider? services = null, string? origin = null)
    {
        var apps = await DockApps.LoadAsync(settings, cancellationToken);
        var granted = apps.Apps.Where(entry => DockRules.Tokens(entry.Value.Surfaces).Contains(surface) && DockRules.Tokens(entry.Value.Grants).Contains("surfaces") && (origin is null || entry.Value.Origin == origin))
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
            return new DockSurfaceView(surface, tab.Name, app.Origin, app.Origin + declared.Path, declared.MinHeight, frame.Sandbox, frame.AllowAttribute, frame.ReferrerPolicy, grants)
            {
                Subjects = declared.Subjects,
                TabId = tab.Id,
                Pairing = new DateTimeOffset(DateTime.SpecifyKind(app.Paired, DateTimeKind.Utc)).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                CanPair = group <= GroupLevels.Admin,
            };
        }

        return null;
    }

    /// <summary>Only complete values of the kinds this surface takes. <c>user</c> and <c>group</c> each belong to one surface.</summary>
    internal static string? Subject(DockSurfaceView surface, string? kind, string? id)
    {
        if (kind is null || id is null || !surface.Subjects.Contains(kind, StringComparer.Ordinal) || surface.Name.StartsWith("account.", StringComparison.Ordinal))
        {
            return null;
        }

        return kind switch
        {
            "user" or "group" when kind == DockSurface.OwnSubject(surface.Name) && Guid.TryParseExact(id, "D", out var guid) && guid != Guid.Empty && id == guid.ToString("D") => id,
            "container" when id.Length is >= 1 and <= 128 && char.IsAsciiLetterOrDigit(id[0]) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-') => id,
            "project" when DockRules.IsToken(id) => id,
            "hostname" => Hostname(id),
            _ => null,
        };
    }

    private static string? Hostname(string value)
    {
        if (value.Length == 0 || value.EndsWith('.') || value.Any(char.IsWhiteSpace) || value.Contains(':'))
        {
            return null;
        }

        string ascii;
        try { ascii = new IdnMapping().GetAscii(value).ToLowerInvariant(); }
        catch (ArgumentException) { return null; }
        var labels = ascii.Split('.');
        if (ascii.Length > 253 || labels.Length < 2 || labels[^1].All(char.IsAsciiDigit) || IPAddress.TryParse(ascii, out _) ||
            labels.Any(label => label.Length is < 1 or > 63 || label[0] == '-' || label[^1] == '-' ||
                label.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')))
        {
            return null;
        }

        return ascii;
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
