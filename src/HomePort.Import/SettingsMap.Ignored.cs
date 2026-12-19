namespace HomePort.Import;

/// <summary>
/// Organizr settings HomePort doesn't act on, as <c>docs/spec</c> lists them (features.md "Later", settings.md). Each
/// is kept in the unmapped bag like any other key; the import report lists the ones that were on in Organizr, so an
/// admin knows what behaves differently after the switch.
/// </summary>
/// <param name="What">What Organizr did, for the report.</param>
/// <param name="Kind"><see cref="ValueKind.Flag"/> or <see cref="ValueKind.Text"/>.</param>
/// <param name="Keys">The config keys; the setting counts as on when any of them is a true flag (or, for text, isn't empty).</param>
public sealed record IgnoredSetting(string What, ValueKind Kind, params string[] Keys);

public static partial class SettingsMap
{
    public static readonly IgnoredSetting[] Ignored =
    [
        new("IP block list: listed addresses were refused everywhere", Text, "blacklisted"),
        new("Extra local IP ranges, treated as the local network", Text, "localIPList"),
        new("Auth proxy sign-in: a trusted proxy's header signed people in", Flag, "authProxyEnabled"),
        new("Automatic sign-in for local clients", Flag, "bypassLoginForLocal"),
        new("No two-factor codes for local clients (HomePort always asks)", Flag, "ignoreTFALocal"),
        new("Inactivity lock screen (HomePort's pages don't lock idle sessions)", Flag, "lockoutSystem", "lockScreen"),
        new("Custom CSS", Text, "customCss", "customThemeCss"),
        new("Custom JavaScript", Text, "customJava", "customThemeJava"),
        new("Redirecting local clients to the local address", Flag, "enableLocalAddressForward"),
        new("Single sign-on into Ombi, Tautulli, Petio or Komga", Flag, "ssoOmbi", "ssoTautulli", "ssoPetio", "ssoKomga"),
        new("Sending logs to Slack or Discord", Flag, "sendLogsToSlack"),
        new("Scheduled backups (back up HomePort's data folder yourself)", Flag, "autoBackupCronEnabled"),
        new("Scheduled self-update", Flag, "autoUpdateCronEnabled"),
    ];
}
