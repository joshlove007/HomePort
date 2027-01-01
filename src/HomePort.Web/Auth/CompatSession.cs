using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Import;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// The Organizr-compatible session: the <c>organizr_token_&lt;uuid&gt;</c> cookie issued next to every HomePort session
/// (so the nginx gate and other Organizr clients keep working) and the install API key. The cookie is only valid while
/// the HomePort session named by its <c>sid</c> claim is.
/// </summary>
internal static class CompatSession
{
    private const string ApiKeyItem = "homeport:compat-api-key";
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(365);

    internal enum TokenState
    {
        Invalid,
        NotApproved,
        WrongBrowser,

        /// <summary>The session is fine but behind the lock screen (<see cref="ScreenLock"/>), and the token is used where it was issued.</summary>
        Locked,
        Valid,
    }

    internal sealed record TokenCheck(TokenState State, CompatTokenClaims? Claims, Sessions.ActiveSession? Session, string? SessionId);

    public static void Register(SignInHooks hooks)
    {
        hooks.OnSignedIn(IssueAsync);
        hooks.OnSigningOut(ClearAsync);
    }

    /// <summary>Signed-in hook: issues the compat cookie for the session <see cref="Sessions.StartAsync"/> just started.</summary>
    public static Task IssueAsync(SignInEvent signIn, CancellationToken cancellationToken) =>
        IssueAsync(signIn.Http, signIn.User, CurrentUser.From(signIn.Http).SessionId, cancellationToken);

    /// <summary>The compat cookie for a session that goes without one that counts, since the public address moved.</summary>
    internal static async Task IssueOwedAsync(HttpContext http, System.Security.Claims.ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var sessionId = principal.FindFirst(HomePortClaims.SessionId)?.Value;
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        if (await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.User).FirstOrDefaultAsync(cancellationToken) is { } user)
        {
            await IssueAsync(http, user, sessionId, cancellationToken);
        }
    }

    private static async Task IssueAsync(HttpContext http, User user, string? sessionId, CancellationToken cancellationToken)
    {
        // An imported Organizr session keeps its own token: a token HomePort issued naming it would be refused.
        if (sessionId is null || sessionId.StartsWith(OrganizrImport.ImportedSessionPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var session = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
        if (session is null)
        {
            return;
        }

        var keys = http.RequestServices.GetRequiredService<CompatKeys>();
        var token = await CreateTokenAsync(http, user, session, cancellationToken);
        var settings = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        CompatCookies.Append(http, await keys.GetCookieNameAsync(cancellationToken), token, session.Expires, hostOnly: settings.OrganizrCookieHostOnly);
    }

    /// <summary>
    /// Deletes the compat cookie wherever it may be: the shared domain, the host, and host-only. Not at an address on trial:
    /// it's the old address's there (and useless anyway once its session is over).
    /// </summary>
    public static async Task ClearAsync(HttpContext http, User? user, CancellationToken cancellationToken)
    {
        if (!http.RequestServices.GetRequiredService<Hosting.HomePortOptions>().Address.IsOnTrial(http))
        {
            CompatCookies.Delete(http, await http.RequestServices.GetRequiredService<CompatKeys>().GetCookieNameAsync(cancellationToken), alsoHostOnly: true);
        }
    }

    /// <summary>Whether the compat cookie only counts for forward auth here (<see cref="SigninSettings.OrganizrCookieForwardAuthOnly"/>).</summary>
    public static async Task<bool> OnlyForForwardAuthAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        return settings.OrganizrCookieOnlyForForwardAuth(services.GetRequiredService<Hosting.HomePortOptions>());
    }

    /// <summary>
    /// Issues the compat cookie again from the account as stored now, for a later signed-in hook that changed what its
    /// claims carry (the profile picture). The browser keeps the last cookie of a name in a response.
    /// </summary>
    public static async Task ReissueAsync(HttpContext http, int userId, CancellationToken cancellationToken)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        if (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken) is { } user)
        {
            await IssueAsync(new SignInEvent(http, user, "reissue", null, new Dictionary<string, string>()), cancellationToken);
        }
    }

    internal static async Task<string> CreateTokenAsync(HttpContext http, User user, Session session, CancellationToken cancellationToken)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var groupName = await db.Groups.AsNoTracking().Where(g => g.Id == user.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken);
        var expires = new DateTimeOffset(session.Expires, TimeSpan.Zero);
        var claims = new CompatTokenClaims(
            user.Id,
            user.Username,
            user.Email,
            await Users.Avatars.Gravatar.VisibleAsync(http.RequestServices.GetRequiredService<SettingsStore>(), user.Image, cancellationToken),
            groupName ?? string.Empty,
            user.GroupId,
            session.Id,
            now,
            expires - now > MaxLifetime ? now + MaxLifetime : expires,
            SessionCookie.PlainHost(http));
        return CompatToken.Create(claims, await http.RequestServices.GetRequiredService<CompatKeys>().GetSigningKeyAsync(cancellationToken));
    }

    /// <summary>
    /// Checks a compat token: <see cref="TokenState.Invalid"/> when it doesn't parse, has a bad signature or has expired,
    /// <see cref="TokenState.NotApproved"/> when its session is gone (revoked, expired, user locked or disabled) or it was
    /// issued over plain http and HomePort moved to https (<see cref="SessionCookie.PlainCounts"/>),
    /// <see cref="TokenState.WrongBrowser"/> when <c>matchUserAgent</c>/<c>matchUserIp</c> say it was issued elsewhere,
    /// <see cref="TokenState.Locked"/> when its session is behind the lock screen (from elsewhere: not approved).
    /// Tokens HomePort issued name their session in <c>sid</c>. A token without one is an Organizr token whose session the
    /// importer carried over (opt-in): its row id is <see cref="OrganizrImport.ImportedSessionId"/> of the token, and a
    /// group change since the token was issued revokes it.
    /// </summary>
    public static async Task<TokenCheck> CheckAsync(HttpContext http, string? token, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var key = await services.GetRequiredService<CompatKeys>().GetSigningKeyAsync(cancellationToken);
        if (CompatToken.Read(token, key, now) is not { } claims)
        {
            return new TokenCheck(TokenState.Invalid, null, null, null);
        }

        if (claims.PlainHost is { } plainHost && !SessionCookie.PlainCounts(http, plainHost, claims.IssuedAt))
        {
            return new TokenCheck(TokenState.NotApproved, claims, null, null);
        }

        var db = services.GetRequiredService<HomePortDb>();
        var imported = string.IsNullOrEmpty(claims.SessionId);
        // HomePort never issues a sid for an imported session, so such a token isn't one of its own.
        if (!imported && claims.SessionId!.StartsWith(OrganizrImport.ImportedSessionPrefix, StringComparison.Ordinal))
        {
            return new TokenCheck(TokenState.NotApproved, claims, null, null);
        }

        var sessionId = imported ? OrganizrImport.ImportedSessionId(token!) : claims.SessionId!;
        // One read decides both whether the session is usable and whether it's behind the lock screen, so a check
        // straddling an unlock can't take a usable session for a gone one (and delete its cookie).
        var snapshot = await Sessions.ReadAsync(db, sessionId, now.UtcDateTime, cancellationToken);
        if ((snapshot.Active ?? snapshot.Locked) is not { } found || found.UserId != claims.UserId)
        {
            return new TokenCheck(TokenState.NotApproved, claims, null, null);
        }

        if (imported && found.GroupId != claims.GroupId)
        {
            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
            db.AccessChanged();
            return new TokenCheck(TokenState.NotApproved, claims, null, null);
        }

        var thisBrowser = await IssuedToThisBrowserAsync(http, db, sessionId, cancellationToken);
        if (snapshot.Active is { } active)
        {
            return thisBrowser ? new TokenCheck(TokenState.Valid, claims, active, sessionId) : new TokenCheck(TokenState.WrongBrowser, claims, null, null);
        }

        // Like a valid token, a locked one only counts from the browser and address it was issued to.
        return thisBrowser ? new TokenCheck(TokenState.Locked, claims, null, sessionId) : new TokenCheck(TokenState.NotApproved, claims, null, null);
    }

    /// <summary>
    /// For a <see cref="TokenState.Locked"/> check: records its session as this request's locked session
    /// (<see cref="ScreenLock.LockedSessionId"/>) so the password can unlock it, with the group an imported Organizr
    /// token was issued for, which the unlock must still find.
    /// </summary>
    internal static void NoteLocked(HttpContext http, TokenCheck check) =>
        ScreenLock.Note(http, check.SessionId!, string.IsNullOrEmpty(check.Claims!.SessionId) ? check.Claims.GroupId : null);

    // Organizr's optional binding of a session to the browser and address it was issued to (local addresses exempt).
    private static async Task<bool> IssuedToThisBrowserAsync(HttpContext http, HomePortDb db, string sessionId, CancellationToken cancellationToken)
    {
        var settings = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<SigninSettings>(SigninSettings.Section, cancellationToken);
        if (!settings.MatchUserAgent && !settings.MatchUserIp)
        {
            return true;
        }

        var session = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => new { s.UserAgent, s.IpAddress }).FirstAsync(cancellationToken);
        var userAgent = http.Request.Headers.UserAgent.ToString();
        if (settings.MatchUserAgent && (session.UserAgent ?? string.Empty) != (userAgent.Length > 500 ? userAgent[..500] : userAgent))
        {
            return false;
        }

        var ip = http.Connection.RemoteIpAddress;
        return !settings.MatchUserIp || (IsLocal(ip) && !(ip is null && Https.EdgeRequests.Is(http))) || session.IpAddress == ip?.ToString();
    }

    internal static bool IsLocal(System.Net.IPAddress? address)
    {
        if (address is null)
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return System.Net.IPAddress.IsLoopback(address) ||
               LocalNetworks.Any(network => network.Contains(address));
    }

    private static readonly System.Net.IPNetwork[] LocalNetworks =
        [System.Net.IPNetwork.Parse("10.0.0.0/8"), System.Net.IPNetwork.Parse("172.16.0.0/12"), System.Net.IPNetwork.Parse("192.168.0.0/16")];

    /// <summary>The compat cookie's value, if the request has one with this install's name.</summary>
    public static async Task<(string Name, string Value)?> FindCookieAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // Most requests carry no compat cookie at all; only then is the settings row worth reading.
        if (!http.Request.Cookies.Keys.Any(name => name.StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal)))
        {
            return null;
        }

        var name = await http.RequestServices.GetRequiredService<CompatKeys>().GetCookieNameAsync(cancellationToken);
        return http.Request.Cookies.TryGetValue(name, out var value) ? (name, value) : null;
    }

    /// <summary>
    /// Checks the <c>Token</c> header or <c>apikey</c> query value against the API key and remembers the answer for
    /// <see cref="IsApiKey"/>, and checks a scoped API token (<see cref="ApiTokens.ApiTokenAuth"/>). Called once per
    /// request while authenticating.
    /// </summary>
    public static async Task ResolveApiKeyAsync(HttpContext http, CancellationToken cancellationToken)
    {
        await ApiTokens.ApiTokenAuth.ResolveAsync(http, cancellationToken);
        string[] presented = [http.Request.Headers["Token"].ToString(), http.Request.Query["apikey"].ToString()];
        if (!presented.Any(value => value.Length == CompatKeys.ApiKeyLength))
        {
            return;
        }

        var key = await http.RequestServices.GetRequiredService<CompatKeys>().GetApiKeyAsync(cancellationToken);
        if (key is not null && presented.Any(value => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(value), Encoding.UTF8.GetBytes(key))))
        {
            http.Items[ApiKeyItem] = key;
        }
    }

    /// <summary>
    /// True when the request carried the install API key, or an API token whose scopes cover the route it matched
    /// (level 0 on compat routes).
    /// </summary>
    public static bool IsApiKey(HttpContext http) =>
        (http.Items.TryGetValue(ApiKeyItem, out var value) && value is string) || ApiTokens.ApiTokenAuth.Covering(http) is not null;

    /// <summary>Whether the install API key the request carried is still the install's.</summary>
    public static async Task<bool> IsStillApiKeyAsync(HttpContext http, CancellationToken cancellationToken) =>
        http.Items.TryGetValue(ApiKeyItem, out var value) && value is string sent &&
        await http.RequestServices.GetRequiredService<CompatKeys>().GetApiKeyAsync(cancellationToken) is { } key &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(key));
}
