using System.Globalization;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;

namespace HomePort.Web.Settings;

/// <summary>
/// The config as <c>/api/v2/launch</c> reads it for one caller: values by key (never a secret), flags, and level checks
/// against the <c>...Auth</c> keys (a caller passes when their group id is at most the key's value).
/// </summary>
internal sealed class LaunchConfig(IReadOnlyDictionary<string, JsonNode?> values, CurrentUser caller)
{
    public CurrentUser Caller { get; } = caller;

    public IReadOnlyDictionary<string, JsonNode?> Values { get; } = values;

    public JsonNode? Value(string key) =>
        !SettingsMap.IsSecretKey(key) && Values.TryGetValue(key, out var value) && !SecretStore.IsMasked(SettingsMap.Scalar(value) as string)
            ? value?.DeepClone()
            : null;

    public string Text(string key) => Convert.ToString(SettingsMap.Scalar(Value(key)), CultureInfo.InvariantCulture) ?? string.Empty;

    // As loosely as the importer reads Organizr's booleans (Loose.Bool): "TRUE" and " Yes " count too.
    public bool Flag(string key) => SettingsMap.Scalar(Value(key)) switch
    {
        bool flag => flag,
        long number => number != 0,
        double number => number != 0,
        string text => text.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes",
        _ => false,
    };

    public bool Meets(string key) => Level(key) is { } level && Caller.Meets(level);

    /// <summary>An <c>...Auth</c> key's group level, or null when it isn't a whole number (then nobody meets it).</summary>
    public int? Level(string key) =>
        int.TryParse(Text(key).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var level) ? level : null;

    /// <summary>Whether a secret is stored for <paramref name="key"/>, without its value.</summary>
    public bool HasSecret(string key) => Values.TryGetValue(key, out var value) && SettingsMap.Scalar(value) is string { Length: > 0 };
}

/// <summary>The <c>settings</c> member of <c>/api/v2/launch</c> (docs/spec/api/misc.md): feature flags, never a token.</summary>
internal static class LaunchSettings
{
    public static Dictionary<string, object?> Build(HttpContext http, LaunchConfig config, object oidcSecretExpiry)
    {
        var cookies = http.Request.Cookies;
        var ip = http.Connection.RemoteIpAddress;
        var oAuthLogin = cookies.ContainsKey("oAuth");
        var jellyfin = config.Flag("ssoJellyfin");
        return new Dictionary<string, object?>
        {
            ["homepage"] = Homepage(http, config),
            ["sso"] = new Dictionary<string, object?>
            {
                ["misc"] = new Dictionary<string, object?>
                {
                    ["oAuthLogin"] = oAuthLogin,
                    ["rememberMe"] = config.Value("rememberMe"),
                    ["rememberMeDays"] = config.Value("rememberMeDays"),
                },
                ["plex"] = new Dictionary<string, object?>
                {
                    ["enabled"] = config.Flag("ssoPlex"),
                    ["cookie"] = cookies.ContainsKey("mpt"),
                    ["machineID"] = config.HasSecret("plexID"),
                    ["token"] = config.HasSecret("plexToken"),
                    ["plexAdmin"] = config.Text("plexAdmin").Length > 0,
                    ["strict"] = config.Flag("plexStrictFriends"),
                    ["oAuthEnabled"] = config.Flag("plexoAuth"),
                    ["backend"] = config.Text(SettingsMap.AuthBackendKey) == "plex",
                },
                ["tautulli"] = App(config, config.Flag("ssoTautulli") && config.Meets("ssoTautulliAuth"), cookies.Keys.Any(k => k.StartsWith("tautulli_token_", StringComparison.Ordinal)), "tautulliURL", null),
                ["overseerr"] = App(config, config.Flag("ssoOverseerr"), cookies.ContainsKey("connect.sid"), "overseerrURL", "overseerrToken"),
                ["petio"] = App(config, config.Flag("ssoPetio"), cookies.ContainsKey("petio_jwt"), "petioURL", "petioToken"),
                ["ombi"] = App(config, config.Flag("ssoOmbi"), cookies.ContainsKey("Auth"), "ombiURL", "ombiToken"),
                ["jellyfin"] = new Dictionary<string, object?>
                {
                    ["enabled"] = jellyfin,
                    ["url"] = jellyfin ? TextOrFalse(config, "jellyfinURL") : false,
                    ["ssoUrl"] = jellyfin ? TextOrFalse(config, "jellyfinSSOURL") : false,
                },
                ["komga"] = App(config, config.Flag("ssoKomga") && config.Meets("ssoKomgaAuth"), cookies.ContainsKey("komga_token"), "komgaURL", null),
            },
            ["ping"] = new Dictionary<string, object?>
            {
                ["onlineSound"] = config.Value("pingOnlineSound"),
                ["offlineSound"] = config.Value("pingOfflineSound"),
                ["statusSounds"] = config.Value("statusSounds"),
                ["auth"] = config.Meets("pingAuth"),
                ["authMessage"] = config.Meets("pingAuthMessage"),
                ["authMs"] = config.Meets("pingAuthMs"),
                ["ms"] = config.Value("pingMs"),
                ["adminRefresh"] = config.Value("adminPingRefresh"),
                ["everyoneRefresh"] = config.Value("otherPingRefresh"),
            },
            ["notifications"] = new Dictionary<string, object?>
            {
                ["backbone"] = config.Value("notificationBackbone"),
                ["position"] = config.Value("notificationPosition"),
            },
            ["lockout"] = new Dictionary<string, object?>
            {
                ["enabled"] = config.Value("lockoutSystem"),
                ["timer"] = config.Value("lockoutTimeout"),
                ["minGroup"] = config.Value("lockoutMinAuth"),
                ["maxGroup"] = config.Value("lockoutMaxAuth"),
            },
            ["user"] = new Dictionary<string, object?>
            {
                ["agent"] = http.Request.Headers.UserAgent.ToString(),
                ["oAuthLogin"] = oAuthLogin,
                ["local"] = CompatSession.IsLocal(ip) && !(ip is null && Https.EdgeRequests.Is(http)),
                ["ip"] = (ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip)?.ToString() ?? "127.0.0.1",
                ["bypass"] = false,
            },
            ["login"] = new Dictionary<string, object?>
            {
                ["rememberMe"] = config.Value("rememberMe"),
                ["rememberMeDays"] = config.Value("rememberMeDays"),
                ["wanDomain"] = config.Value("wanDomain"),
                ["localAddress"] = config.Value("localAddress"),
                ["enableLocalAddressForward"] = config.Value("enableLocalAddressForward"),
            },
            ["misc"] = Misc(http, config, oidcSecretExpiry),
            ["menuLink"] = new Dictionary<string, object?>
            {
                ["githubMenuLink"] = config.Value("githubMenuLink"),
                ["organizrSupportMenuLink"] = config.Value("organizrSupportMenuLink"),
                ["organizrDocsMenuLink"] = config.Value("organizrDocsMenuLink"),
                ["organizrSignoutMenuLink"] = config.Value("organizrSignoutMenuLink"),
                ["organizrFeatureRequestLink"] = config.Value("organizrFeatureRequestLink"),
            },
        };
    }

    private static Dictionary<string, object?> Homepage(HttpContext http, LaunchConfig config) => new()
    {
        ["refresh"] = config.Values.Keys
            .Where(key => key.Contains("Refresh", StringComparison.Ordinal) && IsNumber(config.Value(key)))
            .ToDictionary(key => key, key => config.Value(key), StringComparer.Ordinal),
        ["order"] = config.Values.Keys
            .Where(key => key.StartsWith("homepageOrder", StringComparison.Ordinal))
            .Select(key => (Key: key, Position: IsNumber(config.Value(key)) ? Convert.ToDouble(SettingsMap.Scalar(config.Value(key)), CultureInfo.InvariantCulture) : double.MaxValue))
            .OrderBy(entry => entry.Position)
            .ToDictionary(entry => entry.Key, entry => config.Value(entry.Key), StringComparer.Ordinal),
        ["search"] = new Dictionary<string, object?>
        {
            ["enabled"] = config.Flag("mediaSearch") && config.Meets("mediaSearchAuth") && config.Text("mediaSearchType").Length > 0,
            ["type"] = config.Value("mediaSearchType"),
        },
        ["requests"] = new Dictionary<string, object?> { ["service"] = config.Value("defaultRequestService") },
        ["ombi"] = Requests(http, config, "Ombi", "ombi", "Auth"),
        ["overseerr"] = Requests(http, config, "Overseerr", "overseerr", "connect.sid"),
        ["jackett"] = new Dictionary<string, object?> { ["homepageJackettBackholeDownload"] = config.Flag("homepageJackettBackholeDownload") },
        ["prowlarr"] = new Dictionary<string, object?> { ["homepageProwlarrBackholeDownload"] = config.Flag("homepageProwlarrBackholeDownload") },
        ["options"] = new Dictionary<string, object?>
        {
            ["alternateHomepageHeaders"] = config.Value("alternateHomepageHeaders"),
            ["healthChecksTags"] = config.Value("healthChecksTags"),
            ["titles"] = new Dictionary<string, object?> { ["tautulli"] = config.Value("tautulliHeader") },
        },
        ["media"] = new Dictionary<string, object?> { ["jellyfin"] = config.Flag("homepageJellyfinInstead") },
    };

    /// <summary>A request app's homepage flags, named as Organizr names them (observed; the spec only says <c>{...}</c>).</summary>
    private static Dictionary<string, object?> Requests(HttpContext http, LaunchConfig config, string item, string prefix, string cookie)
    {
        var requests = new Dictionary<string, object?>
        {
            ["enabled"] = config.Flag($"homepage{item}Enabled") && config.Meets($"homepage{item}Auth"),
            ["authView"] = config.Meets($"homepage{item}Auth"),
            ["authRequest"] = config.Meets($"homepage{item}RequestAuth"),
            ["sso"] = config.Flag($"sso{item}"),
            ["cookie"] = http.Request.Cookies.ContainsKey(cookie),
        };
        if (prefix == "ombi")
        {
            requests["alias"] = config.Flag("ombiAlias");
        }
        else
        {
            requests["userSelectTv"] = config.Value("overseerrUserSelectTv");
        }

        foreach (var filter in new[] { "Available", "Unavailable", "Approved", "Unapproved", "Denied" })
        {
            requests[$"{prefix}DefaultFilter{filter}"] = config.Value($"{prefix}DefaultFilter{filter}");
        }

        return requests;
    }

    /// <summary>
    /// An SSO target as <c>settings.sso</c> describes it: flags and the app's URL, never its token. The URL and whether a
    /// token is stored are only told to a caller the SSO is on for; Organizr sends them to everyone, guests included
    /// (auth-and-sso.md §9 item 17).
    /// </summary>
    private static Dictionary<string, object?> App(LaunchConfig config, bool enabled, bool cookie, string urlKey, string? tokenKey)
    {
        var app = new Dictionary<string, object?>
        {
            ["enabled"] = enabled,
            ["cookie"] = cookie,
            ["url"] = enabled ? TextOrFalse(config, urlKey) : false,
        };
        if (tokenKey is not null)
        {
            app["api"] = enabled && config.HasSecret(tokenKey);
        }

        return app;
    }

    /// <summary>The setting's text, or false when it's empty (Organizr's way of saying "not set").</summary>
    private static object TextOrFalse(LaunchConfig config, string key) => config.Text(key) is { Length: > 0 } text ? text : false;

    private static Dictionary<string, object?> Misc(HttpContext http, LaunchConfig config, object oidcSecretExpiry)
    {
        // Like Organizr, only admins learn how HomePort is installed; everyone else gets empty strings.
        var admin = config.Caller.Meets(GroupLevels.Admin);
        var docker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        var referer = http.Request.Headers.Referer.ToString();
        return new Dictionary<string, object?>
        {
            ["installedPlugins"] = admin ? config.Value("installedPlugins") : string.Empty,
            ["installedThemes"] = config.Value("installedThemes"),
            ["docker"] = admin ? docker : string.Empty,
            ["githubCommit"] = admin ? HomePortVersion.Commit : string.Empty,
            ["installType"] = admin ? (docker ? "docker" : "manual") : string.Empty,
            ["oidcSecretExpiry"] = oidcSecretExpiry,
            // HomePort has no Organizr database schema to show.
            ["schema"] = string.Empty,
            ["githubRepo"] = config.Value("githubRepo"),
            ["return"] = referer.Length > 0 ? referer : false,
            ["authDebug"] = config.Value("authDebug"),
            ["minimalLoginScreen"] = config.Value("minimalLoginScreen"),
            ["unsortedTabs"] = config.Value("unsortedTabs"),
            ["authType"] = config.Value("authType"),
            ["authBackend"] = config.Value(SettingsMap.AuthBackendKey),
            ["newMessageSound"] = string.Empty,
            ["uuid"] = config.Value("uuid"),
            ["debugArea"] = config.Caller.Meets(GroupLevels.Admin),
            ["debugErrors"] = config.Value("debugErrors"),
            ["sandbox"] = config.Value("sandbox"),
            ["iframeAllow"] = config.Value("iframeAllow"),
            ["expandCategoriesByDefault"] = config.Value("expandCategoriesByDefault"),
            ["autoCollapseCategories"] = config.Value("autoCollapseCategories"),
            ["autoExpandNavBar"] = config.Value("autoExpandNavBar"),
            ["sideMenuCollapsed"] = config.Value("sideMenuCollapsed"),
            ["collapseSideMenuOnClick"] = config.Value("collapseSideMenuOnClick"),
            ["authProxyOverrideLogout"] = config.Value("authProxyOverrideLogout"),
            ["authProxyLogoutURL"] = config.Value("authProxyLogoutURL"),
            ["disableHomepageModals"] = config.Value("disableHomepageModals"),
            ["checkForUpdate"] = config.Value("checkForUpdate"),
        };
    }

    private static bool IsNumber(JsonNode? value) => SettingsMap.Scalar(value) switch
    {
        long or double => true,
        string text => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
        _ => false,
    };
}
