using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Settings;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// The directory and app sign-on sections whose TLS options the security alerts watch. Their admin pages write an
/// <see cref="Action"/> entry when a save checks TLS less strictly (<see cref="CredentialBindings.WeakensTls"/>), so the
/// alert follows the entry even when the change is undone before the watcher's next look. The entry names the section
/// only, never a setting's value. The watcher's comparison of the stored sections stays the fallback for saves no entry
/// describes (the config API, an import).
/// </summary>
internal static class TlsChanges
{
    public const string Action = "config.tls-weakened";

    private const string Weakened = ": TLS or its certificate check weakened";

    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web);

    /// <summary>Each watched section, how alerts name it, and its defaults (what an unsaved section reads as).</summary>
    public static readonly (string Section, string Label, Func<object> Defaults)[] Sections =
    [
        (LdapSettings.Section, "Directory (LDAP)", () => new LdapSettings()),
        (JellyfinSsoSettings.Section, "Jellyfin sign-on", () => new JellyfinSsoSettings()),
        (SeerrSsoSettings.Section, "Seerr sign-on", () => new SeerrSsoSettings()),
    ];

    public static string Label(string section) => Array.Exists(Sections, s => s.Section == section) ? Array.Find(Sections, s => s.Section == section).Label : section;

    /// <summary>The settings as <see cref="SettingsStore"/> stores them.</summary>
    public static JsonObject Stored(object settings) => JsonSerializer.SerializeToNode(settings, settings.GetType(), StoredJson) as JsonObject ?? [];

    /// <summary>
    /// Adds an <see cref="Action"/> entry to <paramref name="db"/> when saving <paramref name="after"/> over
    /// <paramref name="before"/> weakens <paramref name="section"/>'s TLS; it's written with the caller's next SaveChanges.
    /// </summary>
    public static void AuditIfWeakened(HomePortDb db, CurrentUser caller, TimeProvider time, string section, object before, object after)
    {
        if (CredentialBindings.WeakensTls(section, Stored(before), Stored(after)))
        {
            AdminAudit.Add(db, caller, time, Action, section + Weakened);
        }
    }

    /// <summary>The watched section an <see cref="Action"/> entry names, or null.</summary>
    public static string? SectionIn(string? detail) =>
        detail?.EndsWith(Weakened, StringComparison.Ordinal) == true && detail[..^Weakened.Length] is var section &&
        Array.Exists(Sections, s => s.Section == section)
            ? section
            : null;
}
