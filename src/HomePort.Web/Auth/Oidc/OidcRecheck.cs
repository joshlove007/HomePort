using System.Data;
using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The periodic re-check of single sign-on sessions (a provider's "re-check sign-in every N hours"). On the first page
/// load after N hours, the browser goes to the provider with <c>prompt=none</c> and straight back:
/// <list type="bullet">
/// <item>the provider still knows the person: the session goes on, with a fresh <c>auth_time</c> and group mapping;</item>
/// <item>it says they must sign in again (<c>login_required</c> and the like), refuses the account, or signs in someone
/// else: the HomePort session ends and the sign-in page says why;</item>
/// <item>it can't be reached: the session goes on and the check is tried again later, so an outage never locks
/// anyone out. The trade-off: while the provider is down, nothing ends a session that it would refuse.</item>
/// </list>
/// Only top-level page loads of HomePort's own pages trigger it, never API calls, fetches, frames or the admin pages'
/// live connection, and the page asked for is where the browser ends up.
/// </summary>
internal static partial class OidcRecheck
{
    /// <summary>The sign-in page's <c>?ended=</c> value after a re-check ended the session.</summary>
    public const string EndedNote = "recheck";

    public const string EndedText = "You were signed out because your identity provider asked you to sign in again.";

    /// <summary>How long after a re-check that didn't come back (or met an outage) the next one may start.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);

    private const int MaxHintLength = 6144;

    public static IApplicationBuilder UseOidcRecheck(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        if (IsPageNavigation(http) && await StartIfDueAsync(http) is { } url)
        {
            http.Response.Redirect(url);
            return;
        }

        await next(http);
    });

    /// <summary>
    /// A top-level browser page load of one of HomePort's own pages: a GET for HTML, not marked as a fetch, a frame or a
    /// script by the browser's fetch metadata, and not a sign-in or sign-out page.
    /// </summary>
    internal static bool IsPageNavigation(HttpContext http)
    {
        var request = http.Request;
        var headers = request.Headers;
        if (!HttpMethods.IsGet(request.Method) ||
            (headers.TryGetValue("Sec-Fetch-Mode", out var mode) && mode.ToString() != "navigate") ||
            (headers.TryGetValue("Sec-Fetch-Dest", out var destination) && destination.ToString() != "document") ||
            headers.ContainsKey("X-Requested-With") ||
            !headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase) ||
            headers.Accept.ToString().Contains("blazor-enhanced-nav", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = request.Path;
        if (path.StartsWithSegments(AuthSetup.SignInPath, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/signout", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments(OidcLogout.SignedOutPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return http.GetEndpoint()?.Metadata.GetMetadata<ComponentTypeMetadata>() is not null;
    }

    /// <summary>Whether a session last confirmed at <paramref name="checkedAt"/> is due a re-check. A time ahead (<see cref="ClockAhead"/>) is due now.</summary>
    internal static bool IsDue(DateTime checkedAt, int hours, DateTime now) =>
        hours > 0 && ClockAhead.HasPassed(TimeSpan.FromHours(Math.Min(hours, OidcProviderSettings.MaxRecheckHours)), checkedAt, now);

    private static async Task<string?> StartIfDueAsync(HttpContext http)
    {
        if (CurrentUser.From(http).SessionId is not { } sessionId)
        {
            return null;
        }

        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var db = services.GetRequiredService<HomePortDb>();
        var row = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Method, s.Created, s.ProviderCheckedAt, s.IdTokenHint })
            .FirstOrDefaultAsync(cancellationToken);
        if (OidcSessionInfo.ProviderOf(row?.Method) is not { } providerId || OidcPresets.Find(providerId) is not { } preset)
        {
            return null;
        }

        var store = services.GetRequiredService<SettingsStore>();
        var provider = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(preset.Id), cancellationToken);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (!IsDue(row!.ProviderCheckedAt ?? row.Created, provider.RecheckHours, now.UtcDateTime) || !provider.Enabled ||
            !(await store.GetAsync<OidcSettings>(OidcSettings.Section, cancellationToken)).Enabled ||
            !services.GetRequiredService<OidcRecheckAttempts>().TryStart(sessionId, now))
        {
            return null;
        }

        var request = http.Request;
        var returnUrl = (request.PathBase + request.Path + request.QueryString).ToString();
        // A session from before HomePort followed SHIP: another provider has nothing to say about anybody now.
        if (await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken) && !(await ShipDirectory.ShipMode.ProviderIdsAsync(db, cancellationToken)).Contains(providerId))
        {
            return await EndSessionAsync(http, providerId, sessionId, CurrentUser.From(http).Id!.Value, OnlyShip, returnUrl);
        }

        // Who to re-check (OIDC Core §3.1.2.1). A longer one wouldn't fit in an address.
        var hint = OidcSessionInfo.UnprotectIdToken(services, row.IdTokenHint) is { Length: <= MaxHintLength } token ? token : null;
        // SHIP refuses prompt=none without it, on an error page of its own that never comes back: sign in again instead,
        // which keeps the token.
        if (hint is null && await ShipSignIn.IsShipAsync(services, preset, cancellationToken))
        {
            return await EndSessionAsync(http, providerId, sessionId, CurrentUser.From(http).Id!.Value, "there's no ID token to ask SHIP about", returnUrl);
        }

        try
        {
            return await OidcFlow.StartAsync(http, preset, provider, OidcFlow.IsLocalPath(returnUrl) ? returnUrl : null, linkUserId: null,
                new OidcStartOptions(Prompt: "none", Recheck: SessionConsole.Handle(sessionId), IdTokenHint: hint));
        }
        catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The provider can't be reached from here either: carry on, and try again later.
            LogStartFailed(Logger(http), exception, providerId);
            return null;
        }
    }

    private const string OnlyShip = "HomePort takes its people from SHIP now";

    /// <summary>The provider's answer to a re-check this browser started (the callback hands it over once the state checks out).</summary>
    public static async Task<IResult> CompleteAsync(HttpContext http, string providerId, OidcPending pending)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var query = http.Request.Query;
        var returnUrl = pending.ReturnUrl ?? (http.Request.PathBase + "/").ToString();
        var caller = CurrentUser.From(http);
        // Only the session that started it, and only while it lasts: anything else just goes on to the page.
        if (caller.SessionId is not { } sessionId || caller.Id is not { } userId || SessionConsole.Handle(sessionId) != pending.Recheck)
        {
            return Results.Redirect(returnUrl);
        }

        var snapshot = await OidcSnapshot.ReadAsync(services, providerId, cancellationToken);
        var config = snapshot.Config;
        if (!config.IsUsable(providerId))
        {
            return Results.Redirect(returnUrl);
        }

        var preset = OidcPresets.Find(providerId)!;
        var provider = config.GetProvider(providerId);
        if (pending.Connection != snapshot.Connection)
        {
            return Changed();
        }

        // No verdict on this person: the next re-check (RetryAfter) asks the provider as it's set up now.
        IResult Changed()
        {
            LogKept(Logger(http), providerId, "its settings changed meanwhile");
            return Results.Redirect(returnUrl);
        }

        // Ends the session, unless the provider that said so isn't the one HomePort uses any more.
        async Task<IResult> EndUnlessChangedAsync(string reason)
        {
            try
            {
                return Results.Redirect(await EndSessionAsync(http, providerId, sessionId, userId, reason, returnUrl, snapshot.Connection));
            }
            catch (OidcConnectionChangedException)
            {
                return Changed();
            }
        }

        if (query["error"].ToString() is { Length: > 0 } error)
        {
            var refused = OidcErrors.Answered(OidcErrorPlace.Callback, await OidcRefusals.WhoAsync(http, config, preset, provider), error, query["error_description"]);
            if (refused is OidcProviderUnreachableException)
            {
                LogKept(Logger(http), providerId, refused.LogText);
                return Results.Redirect(returnUrl);
            }

            LogRefused(Logger(http), providerId, refused.LogText);
            return await EndUnlessChangedAsync($"the provider answered {Sanitize(error)}");
        }

        if (query["code"].ToString() is not { Length: > 0 } code)
        {
            return Results.Redirect(returnUrl);
        }

        OidcFlow.Redeemed redeemed;
        var db = services.GetRequiredService<HomePortDb>();
        // What the account's stamp was before asking the provider: a sign-out everywhere or reset meanwhile wins over this answer.
        var stamp = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken);
        try
        {
            redeemed = await OidcFlow.RedeemAsync(http, snapshot, preset, provider, pending, code);
        }
        catch (OidcConnectionChangedException)
        {
            return Changed();
        }
        catch (OidcProviderUnreachableException exception)
        {
            LogKept(Logger(http), providerId, exception.LogText);
            return Results.Redirect(returnUrl);
        }
        catch (OidcSignInException exception)
        {
            LogRefused(Logger(http), providerId, exception.LogText);
            return await EndUnlessChangedAsync(exception.ProviderSaid is { Length: > 0 } said ? $"the provider answered {said}" : exception.LogText);
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        // As at sign-in: while HomePort follows SHIP, only that SHIP's answer counts, and its second step does.
        if (await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken) &&
            !await ShipDirectory.ShipMode.IsShipAsync(db, providerId, redeemed.Identity.Issuer, cancellationToken))
        {
            return await EndUnlessChangedAsync(OnlyShip);
        }

        await ShipDirectory.ShipMode.UseSecondStepAcrAsync(db, providerId, provider, cancellationToken);
        provider.TrustProviderTwoFactor = await ShipDirectory.ShipMode.SecondStepCountsAsync(db, providerId, redeemed.Identity.Issuer, provider, cancellationToken);

        // The group the person ends up in may now need a second step this session never had (say, newly mapped to
        // Admins): unless this answer proves one, they sign in again, where the rule applies.
        var proved = provider.TrustProviderTwoFactor &&
            OidcAssurance.ProvesSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr);
        var current = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => new { s.SecondFactor, s.User }).FirstOrDefaultAsync(cancellationToken);
        var updateGroups = provider.ShouldUpdateGroups(config.Global);
        string? provedBy = proved ? OidcAssurance.ByProvider : null;
        // The provider's earlier proof counts only while the provider's two-factor is trusted; HomePort's own code always does.
        var hadStep = current?.SecondFactor == OidcAssurance.ByHomePort || (current?.SecondFactor == OidcAssurance.ByProvider && provider.TrustProviderTwoFactor);
        bool NeedsStep(int group) => OidcAssurance.Requires(provider.TwoFactor, group) && !hadStep && !proved;
        if (current?.User is null || NeedsStep(await OidcAccounts.GroupAfterMappingAsync(db, config.Global, current.User, redeemed.MappedGroup, updateGroups, cancellationToken)))
        {
            return await EndUnlessChangedAsync("a second sign-in step is needed for this account");
        }

        var info = OidcSessionInfo.From(providerId, redeemed.IdClaims, null,
            provider.KeepsIdTokenHint(await ShipSignIn.IsShipAsync(services, preset, cancellationToken)) ? OidcSessionInfo.ProtectIdToken(services, redeemed.Tokens.IdToken) : null, now);
        var logouts = services.GetRequiredService<OidcRecentLogouts>();
        int landedIn;
        try
        {
            (landedIn, _) = await OidcAccounts.RefreshAsync(
                db, config.Global, providerId, snapshot.Connection, preset.NameFor(provider), redeemed.Identity.Issuer, redeemed.Identity.Subject, redeemed.MappedGroup, updateGroups, userId, now,
                services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcAccounts)), cancellationToken, expectedStamp: stamp, liveSessionId: sessionId,
                loggedOut: () => logouts.Has(providerId, info.Sid));
        }
        catch (OidcConnectionChangedException)
        {
            return Changed();
        }
        catch (OidcSignInException exception)
        {
            return await EndUnlessChangedAsync(exception.Message);
        }

        // The last-Admin rule may have decided differently by the time the mapping was saved.
        if (NeedsStep(landedIn))
        {
            return await EndUnlessChangedAsync("a second sign-in step is needed for this account");
        }

        if (await ShipDirectory.ShipMode.IsShipAsync(db, providerId, redeemed.Identity.Issuer, cancellationToken))
        {
            await services.GetRequiredService<ShipDirectory.ShipRoles>().RememberAsync(userId, providerId, snapshot.Connection, redeemed.Identity.Issuer, redeemed.Claims, cancellationToken);
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken))
        {
            // Its sid would pass for one of the new provider's.
            if (!await OidcConnection.IsStillAsync(db, providerId, snapshot.Connection, cancellationToken))
            {
                return Changed();
            }

            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ProviderCheckedAt, now)
                // Sensitive actions date the provider's second step by this: a newer sign-in without one doesn't move it.
                .SetProperty(x => x.AuthTime, x => x.SecondFactor == OidcAssurance.ByProvider && !proved ? x.AuthTime : info.AuthTime ?? x.AuthTime)
                .SetProperty(x => x.ProviderSid, x => info.Sid ?? x.ProviderSid)
                .SetProperty(x => x.SecondFactor, x => x.SecondFactor ?? provedBy)
                .SetProperty(x => x.PasswordExpires, x => info.PasswordNeverExpires ? null : info.PasswordExpires ?? x.PasswordExpires)
                .SetProperty(x => x.IdTokenHint, x => info.IdTokenHint ?? x.IdTokenHint), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        // A logout for a new sid that arrived before the line above found no session to end; it's remembered, so end it here.
        if (logouts.Has(providerId, info.Sid))
        {
            return await EndAsync(http, providerId, sessionId, userId, "the provider signed this session out", returnUrl);
        }

        return Results.Redirect(returnUrl);
    }

    /// <summary>Ends the session the re-check was for, says so in the audit log, and shows the sign-in page with a note.</summary>
    private static async Task<IResult> EndAsync(HttpContext http, string providerId, string sessionId, int userId, string reason, string returnUrl) =>
        Results.Redirect(await EndSessionAsync(http, providerId, sessionId, userId, reason, returnUrl));

    // The ending itself; returns where the sign-in page with the note is. With a connection, it's what that one answered, and
    // OidcConnectionChangedException when the provider has another by now: then nothing ends.
    private static async Task<string> EndSessionAsync(HttpContext http, string providerId, string sessionId, int userId, string reason, string returnUrl, string? connection = null)
    {
        // It's decided: neither the ending nor what follows it depends on the request that found out any more.
        http.RequestAborted = CancellationToken.None;
        var services = http.RequestServices;
        var db = services.GetRequiredService<HomePortDb>();
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, http.RequestAborted))
        {
            if (connection is not null)
            {
                await OidcConnection.CheckAsync(db, providerId, connection, http.RequestAborted);
            }

            db.AuditLog.Add(new AuditEntry
            {
                Time = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime,
                UserId = userId,
                Username = CurrentUser.From(http).Username,
                Action = "signout.oidc-recheck",
                Detail = $"Signed out: {providerId} didn't confirm the sign-in again ({Cut(reason)})",
                SessionId = sessionId,
            });
            await db.SaveChangesAsync(http.RequestAborted);
            await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), http.RequestAborted);
            db.AccessChanged();
            await transaction.CommitAsync(http.RequestAborted);
        }

        var logger = Logger(http);
        LogEnded(logger, providerId, userId);
        await Sessions.EndAsync(http);
        return $"{http.Request.PathBase}{AuthSetup.SignInPath}?ended={EndedNote}&{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(returnUrl)}";
    }

    // The provider's error code only (its words are the provider's own), kept to what an error code looks like.
    private static string Sanitize(string error) => new([.. error.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(40)]);

    private static string Cut(string value) => value.Length <= 300 ? value : value[..300];

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcRecheck));

    [LoggerMessage(EventId = 413, Level = LogLevel.Warning, Message = "OIDC: couldn't start the re-check with {Provider}; trying again later")]
    private static partial void LogStartFailed(ILogger logger, Exception exception, string provider);

    [LoggerMessage(EventId = 414, Level = LogLevel.Warning, Message = "OIDC: the re-check with {Provider} couldn't be finished ({Reason}); the session goes on and is checked again later")]
    private static partial void LogKept(ILogger logger, string provider, string reason);

    [LoggerMessage(EventId = 415, Level = LogLevel.Information, Message = "OIDC: the re-check with {Provider} ended a session of user {UserId}")]
    private static partial void LogEnded(ILogger logger, string provider, int userId);

    [LoggerMessage(EventId = 421, Level = LogLevel.Warning, Message = "OIDC: the re-check with {Provider} was refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string provider, string reason);
}

/// <summary>When each session's last re-check started, so one that didn't come back isn't started again on every page load.</summary>
internal sealed class OidcRecheckAttempts(int capacity = 10_000)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _started = new(StringComparer.Ordinal);

    /// <summary>True (and noted) unless one started within <see cref="OidcRecheck.RetryAfter"/>; false while too many are remembered.</summary>
    public bool TryStart(string sessionId, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_started.TryGetValue(sessionId, out var started) && !ClockAhead.HasPassed(OidcRecheck.RetryAfter, started, now))
            {
                return false;
            }

            if (_started.Count >= capacity)
            {
                foreach (var old in _started.Where(pair => ClockAhead.HasPassed(OidcRecheck.RetryAfter, pair.Value, now)).Select(pair => pair.Key).ToList())
                {
                    _started.Remove(old);
                }

                if (_started.Count >= capacity)
                {
                    return false;
                }
            }

            _started[sessionId] = now;
            return true;
        }
    }
}
