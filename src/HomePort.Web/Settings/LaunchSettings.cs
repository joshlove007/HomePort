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
        !SettingsMap.IsSecretKey(key) && Values.TryGetValue(key, out var value) && SettingsMap.Scalar(value) as string != SecretStore.Masked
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

    public bool Meets(string key) =>
        int.TryParse(Text(key).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var level) && Caller.Meets(level);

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
        return new Dictionary<string, object?>
        {
            ["homepage"] = Homepage(config),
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
                ["tautulli"] = config.Flag("ssoTautulli") && config.Meets("ssoTautulliAuth"),
                ["overseerr"] = config.Flag("ssoOverseerr"),
                ["petio"] = config.Flag("ssoPetio"),
                ["ombi"] = config.Flag("ssoOmbi"),
                ["jellyfin"] = new Dictionary<string, object?>
                {
                    ["enabled"] = config.Flag("ssoJellyfin"),
                    ["url"] = config.Value("jellyfinURL"),
                    ["ssoUrl"] = config.Value("jellyfinSSOURL"),
                },
                ["komga"] = config.Flag("ssoKomga") && config.Meets("ssoKomgaAuth"),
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
                ["local"] = CompatSession.IsLocal(ip),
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

    private static Dictionary<string, object?> Homepage(LaunchConfig config) => new()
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
        ["ombi"] = Requests(config, "Ombi", "ombi"),
        ["overseerr"] = Requests(config, "Overseerr", "overseerr"),
        ["jackett"] = Indexer(config, "Jackett"),
        ["prowlarr"] = Indexer(config, "Prowlarr"),
        ["options"] = new Dictionary<string, object?>
        {
            ["alternateHomepageHeaders"] = config.Value("alternateHomepageHeaders"),
            ["healthChecksTags"] = config.Value("healthChecksTags"),
            ["titles"] = new Dictionary<string, object?> { ["tautulli"] = config.Value("tautulliHeader") },
        },
        ["media"] = new Dictionary<string, object?> { ["jellyfin"] = config.Flag("homepageJellyfinInstead") },
    };

    private static Dictionary<string, object?> Requests(LaunchConfig config, string item, string prefix) => new()
    {
        ["enabled"] = config.Flag($"homepage{item}Enabled") && config.Meets($"homepage{item}Auth"),
        ["requests"] = config.Meets($"homepage{item}RequestAuth"),
        ["tvDefault"] = config.Value($"{prefix}TvDefault"),
    };

    private static Dictionary<string, object?> Indexer(LaunchConfig config, string item) => new()
    {
        ["enabled"] = config.Flag($"homepage{item}Enabled") && config.Meets($"homepage{item}Auth"),
        ["backholeDownload"] = config.Flag($"homepage{item}BackholeDownload"),
    };

    private static Dictionary<string, object?> Misc(HttpContext http, LaunchConfig config, object oidcSecretExpiry)
    {
        var docker = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        return new Dictionary<string, object?>
        {
            ["installedPlugins"] = config.Value("installedPlugins"),
            ["installedThemes"] = config.Value("installedThemes"),
            ["docker"] = docker,
            ["githubCommit"] = HomePortVersion.Commit,
            ["installType"] = docker ? "docker" : "manual",
            ["oidcSecretExpiry"] = oidcSecretExpiry,
            // HomePort has no Organizr database schema to show.
            ["schema"] = string.Empty,
            ["githubRepo"] = config.Value("githubRepo"),
            ["return"] = http.Request.Headers.Referer.ToString(),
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
