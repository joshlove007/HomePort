namespace HomePort.Parity;

/// <summary>
/// The allow-list of documented differences. The numbered ones are docs/spec/auth-and-sso.md §9; a case that touches one
/// passes it in <see cref="ParityRules.Divergences"/> and asserts HomePort's documented behaviour itself.
/// </summary>
public static class KnownDivergences
{
    public static Divergence NoExceptionsMember { get; } = new(
        "no-exceptions", "api/index.md, Response envelope", "HomePort never emits response.exceptions (it would leak internals).")
    { IgnoredFields = ["exceptions"] };

    public static Divergence NoPhpSession { get; } = new(
        "no-php-session", "api/auth.md, OIDC", "PHPSESSID is PHP's session; HomePort may keep OIDC state any way it likes.")
    { IgnoredCookies = ["PHPSESSID"] };

    public static Divergence NoUserUuidCookie { get; } = new(
        "no-user-uuid-cookie", "compatibility.md §A.10 and §C", "organizr_user_uuid only labels Organizr's own logs; nothing else reads it.")
    { IgnoredCookies = ["organizr_user_uuid"] };

    public static Divergence OwnSessionCookie { get; } = new(
        "own-session-cookie", "design.md, Authentication and sessions", "HomePort's own session and antiforgery cookies sit next to the compatible token.")
    { IgnoredCookies = ["homeport_session", ".AspNetCore.*"] };

    public static Divergence NoRedirectFlag { get; } = new(
        "sso-no-redirect-flag", "auth-and-sso.md §6.3 and §6.4", "Signing out sets HomePort's homeport_sso_noredirect flag so SSO auto-redirect doesn't sign straight back in, and its homeport_sso_choose cookies let SHIP show who's signing in.")
    { IgnoredCookies = ["homeport_sso_noredirect", "homeport_sso_choose", "homeport_sso_choose_other"] };

    /// <summary>Applied to every comparison.</summary>
    public static IReadOnlyList<Divergence> Always { get; } = [NoExceptionsMember, NoPhpSession, NoUserUuidCookie, OwnSessionCookie, NoRedirectFlag];

    public static Divergence VerifiedSignatures { get; } = new(
        "§9.1", "auth-and-sso.md §9.1", "HomePort verifies JWT signatures and OIDC ID tokens; a forged token is a guest, never a user.");

    /// <summary>
    /// Organizr returns these (user rows); HomePort leaves them out. The baseline side may have them; on HomePort's side
    /// the comparer rejects any of <see cref="SecretFields"/> anywhere in the body, with or without this divergence.
    /// </summary>
    public static Divergence NoSecretsInApi { get; } = new(
        "§9.2", "auth-and-sso.md §9.2, api/users-groups.md", "Password hashes, Plex tokens and 2FA secrets never leave HomePort.")
    { IgnoredFields = ["password", "plex_token"] };

    /// <summary>Property names HomePort must never send (compared ignoring case). The user's own session token is allowed.</summary>
    public static IReadOnlyList<string> SecretFields { get; } =
        ["password", "password_hash", "passwordHash", "plex_token", "plexToken", "tfa_secret", "totp_secret"];

    /// <summary>
    /// String values HomePort must never send: bcrypt hashes, ASP.NET Core Identity v3 hashes and Organizr's
    /// <c>google::&lt;secret&gt;</c> 2FA form.
    /// </summary>
    public static IReadOnlyList<string> SecretValuePrefixes { get; } = ["$2a$", "$2b$", "$2y$", "AQAAAAE", "AQAAAAI", "google::"];

    public static Divergence TrustedProxiesOnly { get; } = new(
        "§9.3", "auth-and-sso.md §9.3", "X-Forwarded-* only counts from trusted proxies. The harness calls HomePort from loopback, which is trusted.");

    public static Divergence NoForwardAuthCookies { get; } = new(
        "no-forward-auth-cookies", "compatibility.md §A.10", "Forward auth never sets a cookie: a stale session cookie makes the caller a guest but isn't deleted there.")
    { IgnoredCookies = ["organizr_token_*"] };

    public static Divergence ServerSideRateLimit { get; } = new(
        "§9.4", "auth-and-sso.md §9.4", "Sign-in is rate limited on the server too; the 403 lockout contract stays.");

    public static Divergence ImageProxyPermission { get; } = new(
        "§9.5", "auth-and-sso.md §9.5", "The homepage image proxy requires the item's permission.");

    public static Divergence NoEmptyGroupOrPromotion { get; } = new(
        "§9.6", "auth-and-sso.md §9.6, api/users-groups.md", "An empty group_id and promotion to Admin by a non-admin are refused.");

    public static Divergence OidcLinkByIdentity { get; } = new(
        "§9.7", "auth-and-sso.md §9.7", "OIDC accounts link by (provider, issuer, subject); admins are never linked automatically.");

    public static Divergence ImportedSessionsOptIn { get; } = new(
        "§9.8", "auth-and-sso.md §9.8", "Imported Organizr sessions are only honoured when the admin opted in.");

    public static Divergence OidcHonoursLock { get; } = new(
        "§9.9", "auth-and-sso.md §9.9", "OIDC sign-ins refuse locked and disabled accounts.");

    /// <summary>
    /// The session cookie, and the other cookies auth-and-sso.md §4.2 lists as not script-readable (<c>lockout</c>), are
    /// HttpOnly (and SameSite=Lax over plain HTTP) where Organizr only adds the flags over HTTPS.
    /// </summary>
    public static Divergence HardenedSessionCookie { get; } = new(
        "§9.10", "auth-and-sso.md §9.10 and §4.2", "HomePort always marks its session cookie HttpOnly (and Secure on HTTPS), even where Organizr doesn't; the same for the lockout cookie.")
    { StricterCookies = ["organizr_token_*", "lockout"] };

    public static Divergence ExplicitCookieDomain { get; } = new(
        "explicit-cookie-domain", "auth-and-sso.md §9.10, development.md (CookieDomain)", "HomePort never derives the parent domain: without HomePort__CookieDomain its cookies are host-only.")
    { AnyDomainCookies = ["organizr_token_*", "jellyfin_credentials", "connect.sid", "mpt"] };

    public static Divergence StatusOmitsHostDetails { get; } = new(
        "status-host-details", "api/misc.md, /status and /launch", "HomePort may omit the PHP version, host paths, user names and PHP extension lists.")
    { IgnoredFields = ["php", "php_user", "userConfigPath", "dependenciesActive", "dependenciesInactive"] };

    /// <summary>
    /// HomePort has the MVP features only (features.md), so its config has no keys for the other homepage items and
    /// plugins and <c>/api/v2/plugins</c> lists Bookmark and SpeedTest only. Members both sides have are still compared.
    /// </summary>
    public static Divergence LaterFeatures { get; } = new(
        "later-features", "features.md, import.md (The config API)", "Keys and plugins of features HomePort doesn't have (Later) are left out; Bookmark has no settings form route.")
    {
        SubsetPaths =
        [
            "$.response.data.settings.homepage.refresh",
            "$.response.data.settings.homepage.order",
            "$.response.data.plugins",
            "$.response.data.plugins.includes",
        ],
    };

    /// <summary>
    /// Organizr tells every caller, guests included, each SSO app's URL and whether its token is stored; HomePort only
    /// a caller the SSO is on for, everyone else gets <c>false</c>.
    /// </summary>
    public static Divergence SsoUrlsForAllowedCallers { get; } = new(
        "sso-urls-for-allowed-callers", "auth-and-sso.md §9.17; api/misc.md, settings.sso", "SSO app URLs and token flags in /launch only go to callers the SSO is on for.")
    {
        IgnoredPaths =
        [
            .. new[] { "tautulli", "overseerr", "petio", "ombi", "komga" }.SelectMany(app => new[] { $"$.response.data.settings.sso.{app}.url", $"$.response.data.settings.sso.{app}.api" }),
            "$.response.data.settings.sso.jellyfin.url",
            "$.response.data.settings.sso.jellyfin.ssoUrl",
        ],
    };

    /// <summary>The same for <c>GET /api/v2/plugins</c>, whose <c>data</c> is the plugin list itself.</summary>
    public static Divergence LaterPlugins { get; } = LaterFeatures with
    {
        SubsetPaths = ["$.response.data"],
        IgnoredPaths = ["$.response.data.Bookmark.api"],
        OptionalPaths = ["$.response.data.Bookmark.api"],
    };

    public static Divergence CsrfInsteadOfFormKey { get; } = new(
        "csrf-instead-of-form-key", "auth-and-sso.md §9.16; api/index.md, FK column; compatibility.md §E #30", "Without the API key, HomePort's own CSRF check answers 401 or 403.")
    { HomePortStatuses = [401, 403] };

    public static Divergence MaskedConfigSecrets { get; } = new(
        "masked-config-secrets", "api/settings.md, GET /api/v2/config; compatibility.md §E #43", "HomePort returns ***Secure*** for every secret setting instead of ciphertext.");

    /// <summary>
    /// Organizr serves the speed test's files to anyone; HomePort's live at <c>/api/plugins/speedtest</c> and need the
    /// plugin on, a signed-in caller within <c>SPEEDTEST-Auth-include</c> and speedtest.js's header, so nobody can burn
    /// the server's bandwidth anonymously (Plugins/Speedtest/SpeedtestAccess.cs). Relaxes nothing; case 60 asserts it.
    /// </summary>
    public static Divergence SpeedtestAccess { get; } = new(
        "speedtest-access", "auth-and-sso.md §9.15; api/plugins.md, Static test endpoints; compatibility.md §E #60", "The speed test endpoints need sign-in, the plugin and a client header.");
}
