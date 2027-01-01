using System.Net;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Signing out together with the identity provider, each part off until an Admin turns it on for a provider. With SHIP
/// the first two are on until an Admin turns them off (<see cref="OidcProviderSettings.SignsOutAtProvider"/>):
/// <list type="bullet">
/// <item>RP-initiated logout: HomePort's sign-out also sends the browser to the provider's <c>end_session_endpoint</c>,
/// which sends it back to <see cref="SignedOutPath"/>;</item>
/// <item>back-channel logout: the provider POSTs a signed <c>logout_token</c> (<see cref="OidcLogoutToken"/>) and HomePort
/// ends the sessions it names;</item>
/// <item>front-channel logout: the provider loads a HomePort address with its <c>sid</c> in a hidden frame (Microsoft
/// Entra does this).</item>
/// </list>
/// Both logout endpoints need no cookie or antiforgery token, are rate-limited per address, answer <c>no-store</c> and
/// write every sign-out they do to the audit log.
/// </summary>
internal static partial class OidcLogout
{
    public const string SignedOutPath = "/signed-out";

    // Longer ID tokens are left out of the sign-out address: some proxies refuse URLs much longer than this.
    private const int MaxHintLength = 4000;

    // A sign-out waits no longer than this for a slow provider.
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    /// <summary>The sign-in page's <c>?ended=</c> value when the browser couldn't be sent to SHIP to sign out there too.</summary>
    public const string StillAtShip = "ship";

    private const long MaxBodyBytes = 64 * 1024;

    public static string BackChannelPath(string providerId) => $"{OidcPending.CookiePath}/{providerId}/backchannel-logout";

    public static string FrontChannelPath(string providerId) => $"{OidcPending.CookiePath}/{providerId}/frontchannel-logout";

    /// <summary>The address to register at the provider as the post-logout redirect URI.</summary>
    public static string SignedOutUrl(string baseUrl) => baseUrl.TrimEnd('/') + SignedOutPath;

    public static IEndpointRouteBuilder MapOidcLogoutEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(OidcPending.CookiePath + "/{provider}/backchannel-logout", (HttpContext http, string provider) => LimitedAsync(http, () => BackChannelAsync(http, provider)))
            .DisableAntiforgery();
        app.MapGet(OidcPending.CookiePath + "/{provider}/frontchannel-logout", (HttpContext http, string provider, string? iss, string? sid) =>
            LimitedAsync(http, () => FrontChannelAsync(http, provider, iss, sid)));
        // Where the provider sends the browser after signing out there: on to the sign-in page (which doesn't send it straight back).
        app.MapGet(SignedOutPath, (HttpContext http) => Results.Redirect(http.Request.PathBase + AuthSetup.SignInPath));
        return app;
    }

    /// <summary>
    /// For HomePort's sign-out, before the session ends (the database only, so nothing slow holds the sign-out up): what
    /// signing out at the provider too needs, when the session is a single sign-on whose provider signs out with
    /// HomePort, else null. <see cref="EndSessionUrlAsync"/> takes it from there once the session has ended.
    /// </summary>
    public static async Task<ProviderSignOut?> PrepareSignOutAsync(HttpContext http)
    {
        var caller = CurrentUser.From(http);
        // Also from behind the lock screen.
        if ((caller.SessionId ?? ScreenLock.LockedSessionId(http)) is not { } sessionId)
        {
            return null;
        }

        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var db = services.GetRequiredService<HomePortDb>();
        var row = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => new { s.Method, s.IdTokenHint, s.UserId, s.User!.Username }).FirstOrDefaultAsync(cancellationToken);
        if (OidcSessionInfo.ProviderOf(row?.Method) is not { } providerId)
        {
            return null;
        }

        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var provider = config.GetProvider(providerId);
        if (!config.IsUsable(providerId) || OidcPresets.Find(providerId) is not { } preset)
        {
            return null;
        }

        var isShip = await ShipSignIn.IsShipAsync(services, preset, cancellationToken);
        return provider.SignsOutAtProvider(isShip) ? new ProviderSignOut(sessionId, row!.UserId, row.Username, preset, provider, row.IdTokenHint, isShip) : null;
    }

    /// <summary>
    /// For HomePort's sign-out, before the session ends: whether it began some other way (a password, the Local account)
    /// while people can also sign in with SHIP. SHIP may be open in a tab then, and HomePort has nothing to end that
    /// with, so the sign-in page says so. Not where an Admin turned signing out at SHIP off.
    /// </summary>
    public static async Task<bool> ShipMayStayAsync(HttpContext http)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var store = services.GetRequiredService<SettingsStore>();
        var db = services.GetRequiredService<HomePortDb>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        if (!config.UsableProviders().Any() || ShipSignIn.Find(config, await ShipSignIn.AddressesAsync(db, store, cancellationToken)) is not { } ship ||
            !config.IsUsable(ship.Id) || !config.GetProvider(ship.Id).SignsOutAtProvider(isShip: true))
        {
            return false;
        }

        var sessionId = CurrentUser.From(http).SessionId ?? ScreenLock.LockedSessionId(http);
        var method = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.Method).FirstOrDefaultAsync(cancellationToken);
        return OidcSessionInfo.ProviderOf(method) != ship.Id;
    }

    /// <summary>Where a sign-out lands when they may still be signed in to SHIP.</summary>
    public static string StillAtShipUrl(HttpContext http) => $"{http.Request.PathBase}{AuthSetup.SignInPath}?ended={StillAtShip}";

    /// <summary>
    /// The provider's sign-out address and name for <paramref name="signOut"/>, or null when the provider has none usable.
    /// SHIP ends some sign-outs on a page that leads nowhere, so a browser is only sent there when it comes back.
    /// </summary>
    public static async Task<(string Url, string ProviderName)?> EndSessionUrlAsync(HttpContext http, ProviderSignOut signOut)
    {
        var services = http.RequestServices;
        var (preset, provider) = (signOut.Preset, signOut.Provider);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        wait.CancelAfter(MaxWait);
        if (await DiscoveryAsync(http, preset, provider, wait.Token) is not { EndSessionEndpoint: { } endpoint } discovery || !OidcHttp.IsSecureUrl(endpoint))
        {
            return null;
        }

        var parameters = new Dictionary<string, string?>
        {
            ["client_id"] = provider.ClientId.Trim(),
            ["post_logout_redirect_uri"] = SignedOutUrl(OidcFlow.BaseUrl(http)),
        };
        if (OidcSessionInfo.UnprotectIdToken(services, signOut.IdTokenHint) is { Length: <= MaxHintLength } hint)
        {
            parameters["id_token_hint"] = hint;
        }

        var url = QueryHelpers.AddQueryString(endpoint, parameters);
        if (signOut.IsShip && !await ShipComesBackAsync(http, discovery, url, parameters, wait.Token))
        {
            LogShipLeftSignedIn(Logger(http), preset.Id, parameters["post_logout_redirect_uri"]!);
            return null;
        }

        var db = services.GetRequiredService<HomePortDb>();
        db.AuditLog.Add(new AuditEntry
        {
            Time = Now(services).UtcDateTime,
            UserId = signOut.UserId,
            Username = signOut.Username,
            Action = "signout.oidc-provider",
            Detail = $"Signed out of HomePort and sent to {preset.Id} to sign out there too",
            SessionId = signOut.SessionId,
        });
        await db.SaveChangesAsync(http.RequestAborted);
        return (url, preset.NameFor(provider));
    }

    private static async Task<bool> ShipComesBackAsync(HttpContext http, OidcDiscovery discovery, string url, Dictionary<string, string?> parameters, CancellationToken cancellationToken)
    {
        // A SHIP that sends logouts itself also asks "Sign out of SHIP?" when there's no ID token (a session from before
        // it was kept). An older one only says they're still signed in.
        var newer = discovery.BackChannelLogoutSupported == true;
        // SHIP refuses its sign-out page inside a frame.
        var framed = http.Request.Headers["Sec-Fetch-Dest"].ToString() is { Length: > 0 } destination && destination != "document";
        return !framed && (newer || parameters.ContainsKey("id_token_hint")) &&
               await http.RequestServices.GetRequiredService<OidcSignOutProbe>().ComesBackAsync(url, parameters["post_logout_redirect_uri"]!, cancellationToken);
    }

    /// <summary><c>POST /api/v2/oidc/{provider}/backchannel-logout</c> (Back-Channel Logout 1.0 §2.5 to §2.8).</summary>
    private static async Task<IResult> BackChannelAsync(HttpContext http, string provider)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        provider = provider.ToLowerInvariant();
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var settings = config.GetProvider(provider);
        if (!config.IsUsable(provider) || OidcPresets.Find(provider) is not { } preset ||
            !settings.AcceptsBackChannelLogout(!settings.BackChannelLogout && await ShipSignIn.IsShipAsync(services, preset, cancellationToken)))
        {
            return Results.NotFound();
        }

        if (http.Request.ContentLength > MaxBodyBytes || !http.Request.HasFormContentType)
        {
            return Error("invalid_request", "Send the logout_token as an application/x-www-form-urlencoded body.");
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxBodyBytes;
        }

        string logoutToken;
        try
        {
            var form = await http.Request.ReadFormAsync(new FormOptions { ValueCountLimit = 20, KeyLengthLimit = 100, ValueLengthLimit = (int)MaxBodyBytes }, cancellationToken);
            logoutToken = form["logout_token"].ToString();
        }
        catch (Exception exception) when (exception is InvalidDataException or (IOException and not AdminApi.RequestBody.RefusedException))
        {
            return Error("invalid_request", "The request body couldn't be read.");
        }

        if (logoutToken.Length == 0)
        {
            return Error("invalid_request", "No logout_token.");
        }

        if (await DiscoveryAsync(http, preset, settings, cancellationToken) is not { } discovery || discovery.MissingField() is not null)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        LogoutRequest request;
        try
        {
            request = await OidcLogoutToken.ValidateAsync(services.GetRequiredService<OidcHttp>(), discovery, settings.ClientId.Trim(), logoutToken, settings.PinnedKeys, Now(services), cancellationToken);
        }
        catch (OidcProviderUnreachableException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (OidcSignInException exception)
        {
            LogRefused(Logger(http), provider, exception.Message);
            return Error("invalid_request", exception.Message);
        }

        // Taken now, so the same token sent twice at once ends sessions once; given back below unless the logout is saved.
        var replay = services.GetRequiredService<OidcLogoutReplay>();
        if (replay.TryUse(provider, request.Jti, request.KeepUntil) != StateUse.Consumed)
        {
            LogRefused(Logger(http), provider, "a logout token was sent again (same jti)");
            return Error("invalid_request", "This logout token was already used.");
        }

        if (request.Sid is { } endedSid)
        {
            services.GetRequiredService<OidcRecentLogouts>().Note(provider, endedSid, signed: true);
        }
        else if (request.Sub is { } endedSubject)
        {
            services.GetRequiredService<OidcRecentLogouts>().NoteSubject(provider, endedSubject);
        }

        try
        {
            await RevokeAsync(services.GetRequiredService<HomePortDb>(), provider, discovery.Issuer!, request.Sid, request.Sub, "signout.oidc-backchannel", Now(services).UtcDateTime, cancellationToken);
        }
        catch
        {
            // Nothing was saved (the database was busy, the request ended): the provider retries with the same token,
            // and that try must count.
            replay.Release(provider, request.Jti);
            throw;
        }

        return Results.Ok();
    }

    /// <summary>
    /// Both logout endpoints: answers <c>no-store</c>, turns away an address that sent too many refused or unmatched
    /// requests (<see cref="OidcLogoutLimiter"/>), and counts this request when it's refused, names nothing here, or
    /// found the provider unreachable.
    /// </summary>
    private static async Task<IResult> LimitedAsync(HttpContext http, Func<Task<IResult>> handle)
    {
        NoStore(http);
        var limiter = http.RequestServices.GetRequiredService<OidcLogoutLimiter>();
        var address = http.Connection.RemoteIpAddress;
        if (limiter.IsBlocked(address))
        {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        var result = await handle();
        if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status400BadRequest or StatusCodes.Status404NotFound or StatusCodes.Status503ServiceUnavailable })
        {
            limiter.RecordFailure(address);
        }

        return result;
    }

    /// <summary>
    /// <c>GET /api/v2/oidc/{provider}/frontchannel-logout?iss=..&amp;sid=..</c>: ends the provider session's HomePort
    /// sessions. <c>sid</c> is required; <c>iss</c>, when sent, must be the provider's (Microsoft Entra sends only
    /// <c>sid</c>). Only the provider's own pages may show it in a frame.
    /// </summary>
    private static async Task<IResult> FrontChannelAsync(HttpContext http, string provider, string? iss, string? sid)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        provider = provider.ToLowerInvariant();
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var settings = config.GetProvider(provider);
        if (!config.IsUsable(provider) || !settings.FrontChannelLogout)
        {
            return Results.NotFound();
        }

        if (string.IsNullOrEmpty(sid) || sid.Length > 500)
        {
            return Results.BadRequest();
        }

        var preset = OidcPresets.Find(provider)!;
        if (await DiscoveryAsync(http, preset, settings, cancellationToken) is not { Issuer: { } issuer } discovery)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!string.IsNullOrEmpty(iss) && !string.Equals(iss, issuer, StringComparison.Ordinal))
        {
            return Results.BadRequest();
        }

        // Nothing proves a front-channel request came from the provider, so one that ends nothing is counted as noise
        // (and not written to the audit log).
        services.GetRequiredService<OidcRecentLogouts>().Note(provider, sid, signed: false);
        if (await RevokeAsync(services.GetRequiredService<HomePortDb>(), provider, issuer, sid, null, "signout.oidc-frontchannel", Now(services).UtcDateTime, cancellationToken) == 0)
        {
            services.GetRequiredService<OidcLogoutLimiter>().RecordFailure(http.Connection.RemoteIpAddress);
        }

        AllowFramingBy(http, ProviderOrigin(discovery));
        return Results.Content("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Signed out</title></head><body></body></html>", "text/html; charset=utf-8");
    }

    /// <summary>
    /// Ends this provider's HomePort sessions that <paramref name="sid"/> and/or <paramref name="sub"/> name (a
    /// <paramref name="sub"/> through its link to a HomePort account), and writes each to the audit log as
    /// <paramref name="action"/>. The accounts' security stamps change too, so a two-factor step in progress ends. A
    /// signed (back-channel) request that matched nothing is written to the audit log once, unless its <paramref name="sid"/>
    /// is a session that had ended already (signing out of HomePort signs out at the provider, which then says so); a
    /// front-channel one isn't.
    /// </summary>
    internal static async Task<int> RevokeAsync(HomePortDb db, string providerId, string issuer, string? sid, string? sub, string action, DateTime now, CancellationToken cancellationToken)
    {
        // One write lock from the lookup to the stamp changes: a sign-in finishing meanwhile either has its session among
        // those ended here, or sees the new stamp when it checks its own (OidcFlow.FinishSignInAsync).
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken)
            : null;
        var method = OidcSessionInfo.MethodFor(providerId);
        var sessions = db.Sessions.Where(s => s.Method == method);
        int? subjectUserId = null;
        if (sub is not null)
        {
            subjectUserId = await db.ExternalLogins.AsNoTracking()
                .Where(l => l.Provider == providerId && l.Issuer == issuer && l.Subject == sub)
                .Select(l => (int?)l.UserId)
                .FirstOrDefaultAsync(cancellationToken);
            sessions = subjectUserId is { } id ? sessions.Where(s => s.UserId == id) : sessions.Where(_ => false);
        }

        if (sid is not null)
        {
            var stored = OidcSessionInfo.StoredSid(sid);
            // Sessions from before sids were hashed kept them as they were, cut at 200 characters; they end within RememberMeDays.
            var legacy = OidcSessionInfo.LegacySid(sid);
            sessions = legacy is null ? sessions.Where(s => s.ProviderSid == stored) : sessions.Where(s => s.ProviderSid == stored || s.ProviderSid == legacy);
        }

        var ended = await sessions.Where(s => !s.Revoked).Select(s => new { s.Id, s.UserId, s.User!.Username }).ToListAsync(cancellationToken);
        var source = action == "signout.oidc-frontchannel" ? "front-channel" : "back-channel";
        if (ended.Count == 0 && source == "front-channel")
        {
            return 0;
        }

        if (ended.Count == 0)
        {
            // A sign-in still waiting for its two-factor code has no session yet; a new stamp ends that challenge too.
            if (subjectUserId is { } waiting)
            {
                await NewStampAsync(db, waiting, cancellationToken);
            }

            if (sid is null || !await sessions.AnyAsync(cancellationToken))
            {
                db.AuditLog.Add(new AuditEntry { Time = now, Action = action, Detail = $"{providerId} sent a {source} logout that matched no HomePort session" });
            }

            await db.SaveChangesAsync(cancellationToken);
            await CommitAsync(transaction, cancellationToken);
            return 0;
        }

        var ids = ended.Select(e => e.Id).ToList();
        await db.Sessions.Where(s => ids.Contains(s.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
        foreach (var userId in ended.Select(e => e.UserId).Distinct())
        {
            await NewStampAsync(db, userId, cancellationToken);
        }

        db.AccessChanged();
        foreach (var session in ended)
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                UserId = session.UserId,
                Username = session.Username,
                Action = action,
                Detail = $"Signed out by {providerId}'s {source} logout",
                SessionId = session.Id,
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        await CommitAsync(transaction, cancellationToken);
        return ended.Count;
    }

    private static Task CommitAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction, CancellationToken cancellationToken) =>
        transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    private static async Task NewStampAsync(HomePortDb db, int userId, CancellationToken cancellationToken)
    {
        var stamp = User.NewSecurityStamp();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, stamp), cancellationToken);
    }

    /// <summary>The origin of the provider's pages (where its sign-out runs), for <c>frame-ancestors</c>; null when there isn't a usable one.</summary>
    internal static string? ProviderOrigin(OidcDiscovery discovery) =>
        new[] { discovery.EndSessionEndpoint, discovery.AuthorizationEndpoint }
            .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && OidcHttp.IsSecureUrl(url) ? SecurityHeaders.Origin(uri) : null)
            .FirstOrDefault(origin => origin is not null && SecurityHeaders.TryNormalizeOrigin(origin, out _));

    // This response only: the provider's origin may frame it, nobody else (X-Frame-Options can't name an origin, so it goes).
    private static void AllowFramingBy(HttpContext http, string? origin)
    {
        var headers = http.Response.Headers;
        headers.Remove("X-Frame-Options");
        headers.ContentSecurityPolicy = $"default-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors {origin ?? "'none'"}";
    }

    private static async Task<OidcDiscovery?> DiscoveryAsync(HttpContext http, OidcPreset preset, OidcProviderSettings provider, CancellationToken cancellationToken)
    {
        try
        {
            return await http.RequestServices.GetRequiredService<OidcHttp>().GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh: false, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            LogDiscoveryFailed(Logger(http), exception, preset.Id);
            return null;
        }
    }

    private static IResult Error(string error, string description) =>
        Results.Json(new Dictionary<string, string> { ["error"] = error, ["error_description"] = description }, statusCode: StatusCodes.Status400BadRequest);

    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
    }

    private static DateTimeOffset Now(IServiceProvider services) => services.GetRequiredService<TimeProvider>().GetUtcNow();

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcLogout));

    [LoggerMessage(EventId = 416, Level = LogLevel.Warning, Message = "OIDC: refused a logout request from {Provider}: {Reason}")]
    private static partial void LogRefused(ILogger logger, string provider, string reason);

    [LoggerMessage(EventId = 417, Level = LogLevel.Warning, Message = "OIDC: {Provider}'s discovery document couldn't be read for signing out")]
    private static partial void LogDiscoveryFailed(ILogger logger, Exception exception, string provider);

    [LoggerMessage(EventId = 418, Level = LogLevel.Warning,
        Message = "OIDC: signed out of HomePort only, because {Provider} wouldn't sign this browser out and send it back. SHIP must be reachable and know this return address for HomePort: {ReturnUrl}")]
    private static partial void LogShipLeftSignedIn(ILogger logger, string provider, string returnUrl);
}

/// <summary>What signing out at the provider too needs, read before HomePort's session ends (<see cref="OidcLogout.PrepareSignOutAsync"/>).</summary>
internal sealed record ProviderSignOut(string SessionId, int UserId, string? Username, OidcPreset Preset, OidcProviderSettings Provider, string? IdTokenHint, bool IsShip)
{
    // The generated ToString would print the encrypted ID token.
    public override string ToString() => $"ProviderSignOut {{ Provider = {Preset.Id} }}";
}

/// <summary>The <c>jti</c>s of logout tokens already used, per provider, kept as long as the token would be accepted.</summary>
internal sealed class OidcLogoutReplay(TimeProvider time)
{
    private readonly OidcConsumedStates _used = new(time, 20_000);

    public StateUse TryUse(string providerId, string jti, DateTimeOffset keepUntil) => _used.TryConsume(Key(providerId, jti), keepUntil);

    /// <summary>Gives a token back after its logout couldn't be saved, so the provider's retry is taken.</summary>
    public void Release(string providerId, string jti) => _used.Forget(Key(providerId, jti));

    private static string Key(string providerId, string jti) => providerId + "\n" + jti;
}

/// <summary>
/// What logouts ended lately: provider sessions (<c>sid</c>), and people a signed logout named without a session
/// (<c>sub</c>), with when. A sign-in from one of them that was still waiting for its two-factor code, or finishing as
/// the logout ran, had no session yet for the logout to end, so it checks here before saving anything and once its
/// session exists (<see cref="OidcFlow.FinishSignInAsync"/>, <see cref="OidcRecheck"/>).
/// </summary>
internal sealed class OidcRecentLogouts(TimeProvider time)
{
    // Longer than a sign-in waits for its two-factor code (five minutes).
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(15);
    private const int MaxSubjects = 20_000;

    // Signed (back-channel) logouts are kept apart: anyone can send front-channel ones, and filling that list mustn't
    // push the provider's real logouts out.
    private readonly OidcConsumedStates _signed = new(time, 20_000);
    private readonly OidcConsumedStates _unsigned = new(time, 20_000);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _subjects = new(StringComparer.Ordinal);

    /// <summary>A logout request named <paramref name="sid"/> (as the provider sent it).</summary>
    public void Note(string providerId, string sid, bool signed) =>
        (signed ? _signed : _unsigned).TryConsume(SidKey(providerId, OidcSessionInfo.StoredSid(sid)!), time.GetUtcNow() + Keep);

    /// <summary>Whether a logout named the session id a sign-in stored (<see cref="OidcSessionInfo.Sid"/>, already in <see cref="OidcSessionInfo.StoredSid"/> form).</summary>
    public bool Has(string providerId, string? storedSid) =>
        storedSid is not null && (_signed.Contains(SidKey(providerId, storedSid)) || _unsigned.Contains(SidKey(providerId, storedSid)));

    /// <summary>A signed logout named <paramref name="subject"/> without a session: their sign-ins started before now end.</summary>
    public void NoteSubject(string providerId, string subject)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_subjects.Count >= MaxSubjects)
            {
                foreach (var old in _subjects.Where(pair => now - pair.Value >= Keep).Select(pair => pair.Key).ToList())
                {
                    _subjects.Remove(old);
                }
            }

            if (_subjects.Count < MaxSubjects || _subjects.ContainsKey(Key(providerId, subject)))
            {
                _subjects[Key(providerId, subject)] = now;
            }
        }
    }

    /// <summary>Whether a signed logout named <paramref name="subject"/> after a sign-in of theirs <paramref name="started"/>.</summary>
    public bool SubjectEndedSince(string providerId, string subject, DateTimeOffset started)
    {
        lock (_lock)
        {
            return _subjects.TryGetValue(Key(providerId, subject), out var ended) && ended >= started && time.GetUtcNow() - ended < Keep;
        }
    }

    private static string Key(string providerId, string value) => providerId + "\n" + OidcSessionInfo.Cut(value);

    private static string SidKey(string providerId, string storedSid) => providerId + "\n" + storedSid;
}

/// <summary>
/// The logout endpoints' rate limit: an address (an IPv6 /64 counts as one) that sent <see cref="PerAddress"/> refused
/// or unmatched requests within a minute is turned away until the minute is over. Only failures count, so a provider
/// that sends valid logouts is never held up by someone else's noise, and nobody can use up a budget it relies on.
/// Memory is bounded: past <see cref="MaxAddresses"/> addresses in one minute, new ones aren't tracked.
/// </summary>
internal sealed class OidcLogoutLimiter(TimeProvider time)
{
    public const int PerAddress = 30;
    public const int MaxAddresses = 10_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private DateTimeOffset _windowStart = DateTimeOffset.MinValue;

    /// <summary>Whether requests from <paramref name="address"/> are turned away for now.</summary>
    public bool IsBlocked(IPAddress? address)
    {
        lock (_lock)
        {
            Roll();
            return _failures.TryGetValue(Key(address), out var count) && count >= PerAddress;
        }
    }

    /// <summary>Counts a refused or unmatched request from <paramref name="address"/>.</summary>
    public void RecordFailure(IPAddress? address)
    {
        lock (_lock)
        {
            Roll();
            var key = Key(address);
            if (_failures.TryGetValue(key, out var count) || _failures.Count < MaxAddresses)
            {
                _failures[key] = count + 1;
            }
        }
    }

    private void Roll()
    {
        var now = time.GetUtcNow();
        if (now - _windowStart >= Window)
        {
            _windowStart = now;
            _failures.Clear();
        }
    }

    // One key per IPv4 address, per IPv6 /64 (what one household or server usually gets).
    private static string Key(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        var bytes = address.GetAddressBytes();
        return Convert.ToHexString(bytes, 0, 8) + "/64";
    }
}
