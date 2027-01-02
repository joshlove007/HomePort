using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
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
    // SSO auto-redirect (as on the admin pages). Where that page's links lead, who can sign in as whom, directory and SSO trust, integration
    // credentials and the URLs they're sent to, certificate checks, and keys HomePort doesn't know are for Admins and
    // the API key.
    private static readonly HashSet<string> CoAdminSections = new(StringComparer.Ordinal) { "portal", "bookmarks", "speedtest", "homepage.speedtest" };

    private static readonly HashSet<string> CoAdminProperties = new(StringComparer.Ordinal)
    {
        "signin.layout", "signin.resetText", "signin.forgotUsernameText", "signin.registerText", "signin.newTab",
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

    // What a person saves without confirming it's them (SignInProof): the homepage's apps, the portal's looks and the
    // plugins, whose stored credentials are bound to their address anyway (CredentialBindings). Everything else asks,
    // a new key and one HomePort doesn't know included.
    private static readonly HashSet<string> OrdinarySections = new(StringComparer.Ordinal)
    {
        "portal", "bookmarks", "avatars", "speedtest", "chat", "healthchecks", "shuckstop",
    };

    private const string HomepageSections = "homepage.";

    /// <summary>Whether an Admin's session confirms it's them before <paramref name="key"/> changes.</summary>
    public static bool NeedsProof(string key)
    {
        var place = SettingsMap.FindSecret(key)?.Name ?? SettingsMap.FindSetting(key)?.Section;
        return !CoAdminMay(key) && (place is null || !(place.StartsWith(HomepageSections, StringComparison.Ordinal) || OrdinarySections.Contains(place)));
    }

    // Which choice under "Confirm it's you" a key that asks follows.
    private static ConfirmGroup GroupOf(string key) =>
        (SettingsMap.FindSecret(key)?.Name ?? SettingsMap.FindSetting(key)?.Section) is { } place && place.StartsWith("sso.", StringComparison.Ordinal)
            ? ConfirmGroup.Apps
            : ConfirmGroup.SignIn;

    private static bool SendsToProvider(string key) =>
        (SettingsMap.FindSecret(key)?.Name ?? (SettingsMap.FindSetting(key) is { } rule ? $"{rule.Section}.{rule.Property}" : null)) is { } place &&
        (place == "signin.layout" || place.StartsWith(OidcSettings.Section + ".", StringComparison.Ordinal));

    /// <summary>What confirms it's them in the body; never a config key.</summary>
    private const string PasswordField = "current_password";
    private const string CodeField = "code";

    /// <summary>Says that giving people admin rights is meant, as in the admin API; never a config key either.</summary>
    private const string RightsField = "giveAdminRights";

    // A config:write API token rotates credentials; it never decides who can sign in, who sees what, where HomePort
    // connects or what it trusts. Everything it may write is listed here (default deny): these secrets (behind
    // CredentialBindings like any other caller, so only for the address already saved), Entra's client secret expiry,
    // a few look-and-wording settings a Co-Admin may change too, and the homepage widgets' order. Never the API key, the
    // install secret, the directory's password, the registration password, any address (URLs, the public sign-in links,
    // the calendar's iCal links), who sees a widget or plugin or whether it's on, iframe policy, payment keys,
    // certificate checks or keys HomePort doesn't know. A new key is denied until it's added here.
    internal static readonly HashSet<string> TokenSecrets = new(StringComparer.Ordinal)
    {
        "oidc.entra.clientSecret", "oidc.synology.clientSecret",
        "sso.jellyfin.apiKey", "sso.seerr.apiKey", "sso.seerr.fallbackPassword",
        "homepage.plex.token", "homepage.unifi.password", "homepage.qbittorrent.password", "homepage.ombi.apiKey",
        "homepage.emby.apiKey", "homepage.sonarr.token", "homepage.radarr.token", "homepage.lidarr.token",
        "homepage.sabnzbd.apiKey", "homepage.nzbget.password", "homepage.transmission.password", "homepage.deluge.password",
        "homepage.rtorrent.password", "homepage.utorrent.password", "homepage.jdownloader.password",
        "homepage.tautulli.apiKey", "homepage.pihole.token", "homepage.adguard.password", "homepage.prompage.token",
        "homepage.misc.youtubeApiKey", "homepage.jackett.apiKey", "homepage.prowlarr.apiKey", "homepage.octoprint.apiKey",
        "homepage.uptimekuma.apiKey", "homepage.healthchecks.apiKey", "homepage.couchpotato.token", "homepage.sickrage.token",
        "homepage.trakt.clientSecret", "homepage.jellystat.apiKey",
    };

    internal static readonly HashSet<string> TokenProperties = new(StringComparer.Ordinal)
    {
        "oidc.entra.clientSecretExpires",
        "portal.title", "portal.unsortedTabs", "portal.expandCategoriesByDefault", "portal.autoCollapseCategories", "portal.autoExpandNavBar",
        "signin.layout", "signin.resetText", "signin.forgotUsernameText", "signin.registerText", "signin.newTab",
        "bookmarks.header", "bookmarks.headerToggle", "bookmarks.refreshMs",
        "homepage.speedtest.header", "homepage.speedtest.headerToggle", "homepage.speedtest.refreshMs",
        "homepage.pihole.combine", "homepage.pihole.headerToggle", "homepage.pihole.refreshMs",
        "homepage.adguard.queriesToggle", "homepage.adguard.queriesBlockedToggle", "homepage.adguard.percentToggle",
        "homepage.adguard.processingToggle", "homepage.adguard.domainListToggle", "homepage.adguard.headerToggle", "homepage.adguard.refreshMs",
    };

    /// <summary>Whether an API token without the <c>admin</c> scope may write <paramref name="key"/> (default deny).</summary>
    public static bool ScopedTokenMay(string key) =>
        (SettingsMap.FindSecret(key) is { } secret && TokenSecrets.Contains(secret.Name)) ||
        (SettingsMap.FindSetting(key) is { } rule && TokenProperties.Contains($"{rule.Section}.{rule.Property}")) ||
        (SettingsMap.FindWidget(key) is { } widget && widget.OrderKeys.Any(order => order.Key == key));

    /// <summary>Validates and applies <paramref name="body"/> for <paramref name="caller"/>; null when it was saved.</summary>
    public static async Task<AdminError?> ApplyAsync(HttpContext http, CurrentUser caller, IReadOnlyDictionary<string, JsonNode?> body, CancellationToken cancellationToken)
    {
        var values = body.Where(entry => !entry.Key.Equals("formKey", StringComparison.OrdinalIgnoreCase) && !entry.Key.Equals(PasswordField, StringComparison.OrdinalIgnoreCase) && !entry.Key.Equals(CodeField, StringComparison.OrdinalIgnoreCase) &&
            !entry.Key.Equals(RightsField, StringComparison.OrdinalIgnoreCase)).ToList();
        if (values.Count == 0)
        {
            return new AdminError(StatusCodes.Status409Conflict, "No data submitted");
        }

        if (caller.IsScopedToken)
        {
            foreach (var (key, _) in values)
            {
                if (!ScopedTokenMay(key))
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, $"{key} can't be changed with this token");
                }
            }
        }
        else if (caller.GroupId != GroupLevels.Admin && values.Any(entry => !CoAdminMay(entry.Key)))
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

        // Before the write: a directory can be slow to check a password. Whether anything that asks really changes is only
        // known in there, so a refusal waits until then.
        (string? Stamp, AdminError? Error) confirmation = default;
        var person = CompatCaller.IsPerson(http, caller);
        if (person && values.Any(entry => NeedsProof(entry.Key)))
        {
            // As the strictest of them asks.
            var group = (await StepUp.SettingsAsync(services, cancellationToken)).Strictest(values.Select(entry => entry.Key).Where(NeedsProof).Select(GroupOf));
            confirmation = await SignInProof.ForApiAsync(
                http, caller, group, Field(body, CodeField), Field(body, PasswordField), "changing sign-in settings", passwordField: PasswordField);
            db.ChangeTracker.Clear();
        }

        // Also before the write, and only for what sends people to a provider: a file can be slow too.
        var files = values.Any(entry => SendsToProvider(entry.Key)) ? await SignInMethods.PrepareSaveAsync(services, cancellationToken, alsoOff: true) : SecretFiles.UnknownCount;
        var saved = await AdminWrite.RunAsync(db, () => SignInMethods.KeepAnAdminWayInAsync(services, files, async () =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            var store = services.GetRequiredService<SettingsStore>();
            var before = person && values.Any(entry => SendsToProvider(entry.Key)) ? await OidcConfig.LoadAsync(store, cancellationToken) : null;
            if (await plan.ApplyAsync(db, services.GetRequiredService<SecretStore>(), now, cancellationToken) is { } error)
            {
                return error;
            }

            // The key and admin tokens have nobody to ask. What asks a person is theirs only as far as a config:write token
            // goes; a setting sent back unchanged, or a secret masked, is no change.
            if (!person && !caller.IsScopedToken && plan.Changed.FirstOrDefault(key => NeedsProof(key) && !ScopedTokenMay(key)) is { } key)
            {
                return new AdminError(StatusCodes.Status403Forbidden,
                    $"{key} can't be changed with the API key or an API token. An Admin changes it on HomePort's admin pages, or here signed in, with {PasswordField}.");
            }

            if (person && plan.Changed.Any(NeedsProof) &&
                (confirmation.Error ?? await SignInProof.StillAsync(db, caller, confirmation.Stamp, cancellationToken)) is { } unconfirmed)
            {
                return unconfirmed;
            }

            if (before is not null && await RightsProblemAsync(db, store, before, Field(body, RightsField), cancellationToken) is { } rights)
            {
                return rights;
            }

            if (plan.Changed.Count > 0)
            {
                AdminAudit.Add(db, caller, time, "config.update", "Config keys: " + string.Join(", ", plan.Changed) +
                    (plan.Forgotten.Count > 0 ? "; switched off with it: " + string.Join("; ", plan.Forgotten) : string.Empty));
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }, cancellationToken, named: !caller.IsScopedToken), cancellationToken);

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

    /// <summary>As the single sign-on pages and the admin API: who would get admin rights is said first, and what has to wait for an Admin waits.</summary>
    private static async Task<AdminError?> RightsProblemAsync(HomePortDb db, SettingsStore store, OidcConfig before, string? meant, CancellationToken cancellationToken)
    {
        var saved = await OidcConfig.LoadAsync(store, cancellationToken);
        var after = OidcAdminRights.Holding(before, saved);
        foreach (var (id, provider) in after.Providers.Where(p => p.Value != saved.Providers[p.Key]))
        {
            if (saved.Providers[id].Damaged)
            {
                // As the shared settings' page: a copy no longer says that it only stands in, and would be saved over what can still be read.
                return AdminWrite.Damaged;
            }

            await store.SaveAsync(OidcProviderSettings.SectionFor(id), provider, cancellationToken);
        }

        return await OidcAdminRights.QuestionAsync(db, before, after, cancellationToken) is { } question && !(bool.TryParse(meant, out var yes) && yes)
            ? new AdminError(StatusCodes.Status409Conflict, $"{question.Text} Send {RightsField}: true with the change if that's meant.", Code: "signin.gives-admin-rights")
            : null;
    }

    private static string? Field(IReadOnlyDictionary<string, JsonNode?> body, string name) => body.TryGetValue(name, out var value) ? Text(value) : null;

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
