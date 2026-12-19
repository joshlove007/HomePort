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
        Valid,
    }

    internal sealed record TokenCheck(TokenState State, CompatTokenClaims? Claims, Sessions.ActiveSession? Session, string? SessionId);

    public static void Register(SignInHooks hooks)
    {
        hooks.OnSignedIn(IssueAsync);
        hooks.OnSigningOut(ClearAsync);
    }

    /// <summary>Signed-in hook: issues the compat cookie for the session <see cref="Sessions.StartAsync"/> just started.</summary>
    public static async Task IssueAsync(SignInEvent signIn, CancellationToken cancellationToken)
    {
        var http = signIn.Http;
        // An imported Organizr session keeps its own token: a token HomePort issued naming it would be refused.
        if (CurrentUser.From(http).SessionId is not { } sessionId || sessionId.StartsWith(OrganizrImport.ImportedSessionPrefix, StringComparison.Ordinal))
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
        var token = await CreateTokenAsync(http, signIn.User, session, cancellationToken);
        CompatCookies.Append(http, await keys.GetCookieNameAsync(cancellationToken), token, session.Expires);
    }

    public static async Task ClearAsync(HttpContext http, User? user, CancellationToken cancellationToken) =>
        CompatCookies.Delete(http, await http.RequestServices.GetRequiredService<CompatKeys>().GetCookieNameAsync(cancellationToken));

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
            user.Image,
            groupName ?? string.Empty,
            user.GroupId,
            session.Id,
            now,
            expires - now > MaxLifetime ? now + MaxLifetime : expires);
        return CompatToken.Create(claims, await http.RequestServices.GetRequiredService<CompatKeys>().GetSigningKeyAsync(cancellationToken));
    }

    /// <summary>
    /// Checks a compat token: <see cref="TokenState.Invalid"/> when it doesn't parse, has a bad signature or has expired,
    /// <see cref="TokenState.NotApproved"/> when its session is gone (revoked, expired, user locked or disabled),
    /// <see cref="TokenState.WrongBrowser"/> when <c>matchUserAgent</c>/<c>matchUserIp</c> say it was issued elsewhere.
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

        var db = services.GetRequiredService<HomePortDb>();
        var imported = string.IsNullOrEmpty(claims.SessionId);
        // HomePort never issues a sid for an imported session, so such a token isn't one of its own.
        if (!imported && claims.SessionId!.StartsWith(OrganizrImport.ImportedSessionPrefix, StringComparison.Ordinal))
        {
            return new TokenCheck(TokenState.NotApproved, claims, null, null);
        }

        var sessionId = imported ? OrganizrImport.ImportedSessionId(token!) : claims.SessionId!;
        var active = await Sessions.FindActiveAsync(db, sessionId, now.UtcDateTime, cancellationToken);
        if (active is null || active.UserId != claims.UserId)
        {
            return new TokenCheck(TokenState.NotApproved, claims, null, null);
        }

        if (imported && active.GroupId != claims.GroupId)
        {
            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
            db.AccessChanged();
            return new TokenCheck(TokenState.NotApproved, claims, null, null);
        }

        return await IssuedToThisBrowserAsync(http, db, sessionId, cancellationToken)
            ? new TokenCheck(TokenState.Valid, claims, active, sessionId)
            : new TokenCheck(TokenState.WrongBrowser, claims, null, null);
    }


    /// <summary>
    /// The session a token names, as <see cref="CheckAsync"/> finds it: its <c>sid</c>, or for an imported Organizr token
    /// the imported row's id. Null for a token naming an imported session itself, which HomePort never issues.
    /// </summary>
    internal static string? SessionIdOf(CompatTokenClaims claims, string token) =>
        string.IsNullOrEmpty(claims.SessionId) ? OrganizrImport.ImportedSessionId(token)
        : claims.SessionId.StartsWith(OrganizrImport.ImportedSessionPrefix, StringComparison.Ordinal) ? null
        : claims.SessionId;

    /// <summary>
    /// For a token whose session is behind the lock screen: records it as this request's locked session
    /// (<see cref="ScreenLock.LockedSessionId"/>) so the password can unlock it, but like a valid token only from the
    /// browser and address it was issued to while <c>matchUserAgent</c>/<c>matchUserIp</c> are on.
    /// </summary>
    internal static async Task<bool> NoteIfLockedAsync(HttpContext http, CompatTokenClaims claims, string token, CancellationToken cancellationToken)
    {
        if (SessionIdOf(claims, token) is not { } sessionId)
        {
            return false;
        }

        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        if (!await ScreenLock.IsLockedAsync(db, sessionId, claims.UserId, now, cancellationToken))
        {
            return false;
        }

        // As in CheckAsync: an imported Organizr token is revoked once its user's group changed since it was issued.
        if (string.IsNullOrEmpty(claims.SessionId) &&
            await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.User!.GroupId).FirstAsync(cancellationToken) != claims.GroupId)
        {
            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
            db.AccessChanged();
            return false;
        }

        if (!await IssuedToThisBrowserAsync(http, db, sessionId, cancellationToken))
        {
            return false;
        }

        ScreenLock.Note(http, sessionId);
        return true;
    }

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
        return !settings.MatchUserIp || IsLocal(ip) || session.IpAddress == ip?.ToString();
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
            http.Items[ApiKeyItem] = true;
        }
    }

    /// <summary>
    /// True when the request carried the install API key, or an API token whose scopes cover the route it matched
    /// (level 0 on compat routes).
    /// </summary>
    public static bool IsApiKey(HttpContext http) =>
        (http.Items.TryGetValue(ApiKeyItem, out var value) && value is true) || ApiTokens.ApiTokenAuth.Covering(http) is not null;
}
