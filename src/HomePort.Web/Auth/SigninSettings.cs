using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Auth;

/// <summary>
/// The sign-in page and session rules (settings section <c>signin</c>, the names docs/import.md uses). Which passwords
/// are checked lives in <see cref="LdapSettings.Mode"/>.
/// </summary>
internal sealed class SigninSettings : ReadableWhenDamaged
{
    public const string Section = "signin";

    public const string LayoutClassic = "classic";
    public const string LayoutSsoFirst = "sso_first";
    public const string LayoutSsoOnly = "sso_only";

    /// <summary><c>oidcLoginLayout</c>: <c>classic</c>, <c>sso_first</c> or <c>sso_only</c>. Only applies when there is at least one SSO button.</summary>
    public string Layout { get; set; } = LayoutSsoFirst;

    /// <summary><c>loginResetUrl</c>: external "Forgot password?" link. Only http(s) URLs are shown.</summary>
    public string? ResetUrl { get; set; }

    /// <summary><c>loginResetText</c>.</summary>
    public string? ResetText { get; set; }

    /// <summary><c>loginForgotUsernameUrl</c>: external "Forgot username?" link, hidden when empty. Only http(s) URLs are shown.</summary>
    public string? ForgotUsernameUrl { get; set; }

    /// <summary><c>loginForgotUsernameText</c>.</summary>
    public string? ForgotUsernameText { get; set; }

    /// <summary><c>loginRegisterUrl</c>: external "Create account" link. Only http(s) URLs are shown.</summary>
    public string? RegisterUrl { get; set; }

    /// <summary><c>loginRegisterText</c>.</summary>
    public string? RegisterText { get; set; }

    /// <summary><c>loginLinksNewTab</c>: open those links in a new tab.</summary>
    public bool NewTab { get; set; } = true;

    /// <summary><c>rememberMeDays</c>: session length when "remember me" is ticked, and for new directory accounts.</summary>
    public int RememberMeDays { get; set; } = 7;

    /// <summary><c>rememberMe</c>: tick "remember me" on the sign-in page by default.</summary>
    public bool RememberMeDefault { get; set; } = true;

    /// <summary><c>loginAttempts</c>: failed attempts before a lockout.</summary>
    public int MaxLoginAttempts { get; set; } = 5;

    /// <summary><c>loginLockout</c>: lockout length in milliseconds.</summary>
    public int LockoutMs { get; set; } = 60000;

    /// <summary><c>matchUserAgents</c>: an Organizr-compatible session cookie only works from the browser it was issued to.</summary>
    public bool MatchUserAgent { get; set; }

    /// <summary><c>matchUserIP</c>: an Organizr-compatible session cookie only works from the address it was issued to (local addresses exempt).</summary>
    public bool MatchUserIp { get; set; }

    /// <summary>
    /// <c>organizr_token_&lt;uuid&gt;</c> only counts for forward auth (<c>/api/v2/auth/...</c>, <c>/auth/check</c> and
    /// the built-in gate's shared-cookie check), never as a HomePort session on HomePort's own pages and API. Null (the
    /// default) means on when <c>HomePort__CookieDomain</c> is set, since then every host under that domain receives
    /// the cookie, and off otherwise, as Organizr behaves. See <see cref="OrganizrCookieOnlyForForwardAuth"/>.
    /// </summary>
    public bool? OrganizrCookieForwardAuthOnly { get; set; }

    /// <summary>
    /// Stop putting <c>organizr_token_&lt;uuid&gt;</c> on <c>HomePort__CookieDomain</c>: it's set on HomePort's host only.
    /// For when no gate on another host reads it any more (the nginx gate retired, built-in gate apps on host-only cookies).
    /// </summary>
    public bool OrganizrCookieHostOnly { get; set; }

    /// <summary>Retires the pre-migration homeport_session fallback, required before gated docking.</summary>
    public bool RetireLegacySessionCookie { get; set; }

    /// <summary>
    /// When <see cref="OrganizrCookieHostOnly"/> was last turned on. Copies set on the cookie domain by sessions made
    /// before then stay in browsers until those sessions end. Null while it's off, or when it was turned on before
    /// HomePort kept this (then every session still running may have one).
    /// </summary>
    public DateTime? OrganizrCookieHostOnlySince { get; set; }

    /// <summary>What <see cref="OrganizrCookieForwardAuthOnly"/> means now, with its default applied.</summary>
    public bool OrganizrCookieOnlyForForwardAuth(Hosting.HomePortOptions options) =>
        OrganizrCookieForwardAuthOnly ?? !string.IsNullOrWhiteSpace(options.CookieDomain);

    /// <summary>Optional heading for the sign-in page; "Sign in" when empty.</summary>
    public string? Title { get; set; }

    /// <summary>Optional text under the heading (plain text).</summary>
    public string? Text { get; set; }

    /// <summary>
    /// Other hosts the sign-in page may send people back to after signing in (the <c>rd</c> parameter), for example
    /// <c>sonarr.example.com</c> or <c>*.example.com</c>. HomePort's own host is always allowed.
    /// </summary>
    public List<string> ReturnHosts { get; set; } = [];

    /// <summary>Properties other code (or a newer version) wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    public TimeSpan RememberedLifetime => TimeSpan.FromDays(Math.Clamp(RememberMeDays, 1, 365));

    public TimeSpan LockoutLength => TimeSpan.FromMilliseconds(Math.Max(LockoutMs, 0));

    public int MaxAttempts => Math.Max(MaxLoginAttempts, 1);

    /// <summary>
    /// Copies only what the sign-in page shows (layout, title, text, the links' words) from <paramref name="other"/>: what a
    /// co-admin may change. Where the links lead, lockouts, session rules and return hosts stay as they are.
    /// </summary>
    public void CopyPageTextFrom(SigninSettings other)
    {
        Layout = other.Layout;
        Title = other.Title;
        Text = other.Text;
        ResetText = other.ResetText;
        ForgotUsernameText = other.ForgotUsernameText;
        RegisterText = other.RegisterText;
        NewTab = other.NewTab;
    }

    protected override void BeStrict() =>
        (Layout, MatchUserAgent, MatchUserIp, OrganizrCookieForwardAuthOnly, OrganizrCookieHostOnly, RetireLegacySessionCookie) = (LayoutClassic, true, true, true, true, true);
}
