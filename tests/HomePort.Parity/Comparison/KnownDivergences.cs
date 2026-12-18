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

    /// <summary>Applied to every comparison.</summary>
    public static IReadOnlyList<Divergence> Always { get; } = [NoExceptionsMember, NoPhpSession, NoUserUuidCookie, OwnSessionCookie];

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

    public static Divergence HardenedSessionCookie { get; } = new(
        "§9.10", "auth-and-sso.md §9.10", "HomePort always marks its session cookie HttpOnly (and Secure on HTTPS), even where Organizr doesn't.")
    { StricterCookies = ["organizr_token_*"] };

    public static Divergence StatusOmitsHostDetails { get; } = new(
        "status-host-details", "api/misc.md, /status and /launch", "HomePort may omit the PHP version, host paths and user names.")
    { IgnoredFields = ["php", "php_user", "userConfigPath"] };

    public static Divergence CsrfInsteadOfFormKey { get; } = new(
        "csrf-instead-of-form-key", "api/index.md, FK column; compatibility.md §E #30", "Without the API key, HomePort's own CSRF check answers 401 or 403.")
    { HomePortStatuses = [401, 403] };

    public static Divergence MaskedConfigSecrets { get; } = new(
        "masked-config-secrets", "api/settings.md, GET /api/v2/config; compatibility.md §E #43", "HomePort returns ***Secure*** for every secret setting instead of ciphertext.");
}
