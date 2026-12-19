using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Settings;

/// <summary>
/// <c>PUT /api/v2/config</c> (docs/spec/api/settings.md): writes each Organizr key where <see cref="SettingsMap"/> says
/// it lives (a settings property, a secret, a homepage widget) and anything else to the unmapped bag, or to the secret
/// store when its name or anything inside its value looks like a secret, or it's kept there already. Secrets follow <see cref="SecretStore.ApplyAsync"/>: <see cref="SecretStore.Masked"/>
/// keeps the stored value, an empty string clears it. All of it is one transaction, recorded in the audit log by key
/// name only.
/// </summary>
internal static class ConfigUpdate
{
    public const int MaxKeyLength = 100;

    /// <summary>The install secret signs every compatible session token; HomePort keeps the one it has.</summary>
    public const string HashKey = "organizrHash";

    /// <summary>The install id names the session cookie; changing it would sign everybody out of the gate.</summary>
    public const string UuidKey = "uuid";

    public const string ApiKeyKey = "organizrAPI";

    // What a Co-Admin may change: how the portal looks and what the homepage shows, the sign-in page's wording and the
    // SSO auto-redirect (as on the admin pages). Who can sign in as whom, directory and SSO trust, integration
    // credentials and the URLs they're sent to, certificate checks, and keys HomePort doesn't know are for Admins and
    // the API key.
    private static readonly HashSet<string> CoAdminSections = new(StringComparer.Ordinal) { "portal", "bookmarks", "speedtest", "homepage.speedtest" };

    private static readonly HashSet<string> CoAdminProperties = new(StringComparer.Ordinal)
    {
        "signin.layout", "signin.resetUrl", "signin.resetText", "signin.registerUrl", "signin.registerText", "signin.newTab",
        "oidc.autoRedirect", "oidc.autoRedirectProvider",
        "homepage.pihole.combine", "homepage.pihole.headerToggle", "homepage.pihole.refreshMs",
        "homepage.adguard.queriesToggle", "homepage.adguard.queriesBlockedToggle", "homepage.adguard.percentToggle",
        "homepage.adguard.processingToggle", "homepage.adguard.domainListToggle", "homepage.adguard.headerToggle", "homepage.adguard.refreshMs",
    };

    /// <summary>Whether a Co-Admin may write <paramref name="key"/>.</summary>
    public static bool CoAdminMay(string key) =>
        !IsCertificateKey(key) &&
        (SettingsMap.FindSetting(key) is { } rule
            ? CoAdminSections.Contains(rule.Section) || CoAdminProperties.Contains($"{rule.Section}.{rule.Property}")
            : SettingsMap.FindWidget(key) is not null);

    /// <summary>
    /// <c>&lt;app&gt;DisableCertCheck</c> and <c>&lt;app&gt;UseCustomCertificate</c>, for every app: turning a certificate
    /// check off (or trusting the uploaded CA) is how a connection gets intercepted, so only Admins decide it.
    /// </summary>
    public static bool IsCertificateKey(string key) =>
        key.EndsWith("DisableCertCheck", StringComparison.OrdinalIgnoreCase) || key.EndsWith("UseCustomCertificate", StringComparison.OrdinalIgnoreCase);

    /// <summary>Validates and applies <paramref name="body"/> for <paramref name="caller"/>; null when it was saved.</summary>
    public static async Task<AdminError?> ApplyAsync(HttpContext http, CurrentUser caller, IReadOnlyDictionary<string, JsonNode?> body, CancellationToken cancellationToken)
    {
        var values = body.Where(entry => !entry.Key.Equals("formKey", StringComparison.OrdinalIgnoreCase)).ToList();
        if (values.Count == 0)
        {
            return new AdminError(StatusCodes.Status409Conflict, "No data submitted");
        }

        if (caller.GroupId != GroupLevels.Admin && values.Any(entry => !CoAdminMay(entry.Key)))
        {
            return AdminError.NotAuthorized;
        }

        var plan = new ConfigPlan();
        foreach (var (key, value) in values)
        {
            if (plan.Add(key, value) is { } invalid)
            {
                return invalid;
            }
        }

        var services = http.RequestServices;
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var saved = await AdminWrite.RunAsync(db, async () =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (await plan.ApplyAsync(db, services.GetRequiredService<SecretStore>(), now, cancellationToken) is { } error)
            {
                return error;
            }

            if (plan.Changed.Count > 0)
            {
                AdminAudit.Add(db, caller, time, "config.update", "Config keys: " + string.Join(", ", plan.Changed));
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }, cancellationToken);

        // The gate hands Jellyfin's session to Jellyfin's host (JellyfinHandoff), so it reads those settings again. The
        // settings are committed: reload even if the caller has gone, and before anything else that can be cancelled,
        // since a retried PUT changes nothing and wouldn't reload.
        if (saved is null && plan.Changed.Any(IsJellyfinGateKey))
        {
            await services.GetRequiredService<Gate.Proxy.GateConfig>().ReloadAsync(CancellationToken.None);
        }

        // Committed: Pi-holes no longer configured as saved get their cached sessions logged out.
        if (saved is null && plan.Changed.Any(key => key is "piholeURL" or "piholeToken"))
        {
            await Homepage.Widgets.Pihole.PiholeSource.ReconcileAsync(services, cancellationToken);
        }

        return saved;
    }

    private static bool IsJellyfinGateKey(string key) =>
        key.Equals("ssoJellyfin", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("jellyfinURL", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("jellyfinSSOURL", StringComparison.OrdinalIgnoreCase);

    /// <summary>A JSON body value as text: null is empty, objects and arrays are their JSON.</summary>
    internal static string Text(JsonNode? value) => value switch
    {
        null => string.Empty,
        JsonValue => Convert.ToString(SettingsMap.Scalar(value), CultureInfo.InvariantCulture) ?? string.Empty,
        _ => value.ToJsonString(),
    };

    /// <summary>A JSON body value in the form <see cref="SettingsMap.ToSetting"/> takes; a list may come as an array.</summary>
    internal static object? Raw(JsonNode? value) => value switch
    {
        null => string.Empty,
        JsonArray items => string.Join(',', items.Select(Text)),
        JsonObject => value.ToJsonString(),
        _ => SettingsMap.Scalar(value),
    };

    /// <summary><see cref="Raw(JsonNode?)"/> for <paramref name="rule"/>: a setting that holds JSON keeps an array or object as its JSON.</summary>
    internal static object? Raw(SettingRule rule, JsonNode? value) =>
        rule.Kind == ValueKind.JsonText && value is JsonArray or JsonObject ? value.ToJsonString() : Raw(value);
}
