using HomePort.Data;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// "Confirm with &lt;provider&gt;" for a sensitive action: the signed-in person signs in at the provider again
/// (<c>prompt=login</c>, <c>max_age=0</c>), and only if it comes back as an identity already theirs, with a second
/// step, is this session's proof updated (<see cref="Session.ConfirmedAt"/>). It never signs anyone in, links anything or
/// changes groups. The outcome travels back to the page in <c>?confirm=</c>.
/// </summary>
internal static partial class OidcConfirm
{
    public const string Path = "/oidc/{provider}/confirm";

    public const string ResultParameter = "confirm";

    public const string AuditAction = "stepup.confirm";

    // As the ID token checks allow.
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(2);

    public static string Url(string providerId, string returnUrl) =>
        QueryHelpers.AddQueryString($"oidc/{providerId}/confirm", "rd", returnUrl);

    /// <summary>To confirm linking or unlinking a sign-in (<see cref="SignInProof"/>): any provider that's already linked will do.</summary>
    public static string SignInsUrl(string providerId, string returnUrl) =>
        QueryHelpers.AddQueryString(Url(providerId, returnUrl), SignInsParameter, "1");

    public const string SignInsParameter = "signins";

    public static async Task<IResult> StartAsync(HttpContext http, string providerId, string? rd, bool signIns = false)
    {
        var returnUrl = OidcFlow.IsLocalPath(rd) && ReturnUrls.IsPage(http.Request, rd!) ? rd! : (http.Request.PathBase + "/").ToString();
        var caller = CurrentUser.From(http);
        if (caller.Id is not { } userId || caller.SessionId is not { } sessionId ||
            await MayUseAsync(http, providerId, caller, userId, sessionId, signIns) is not { } secondStep)
        {
            return Back(returnUrl, "unavailable");
        }

        var store = http.RequestServices.GetRequiredService<SettingsStore>();
        var provider = (await OidcConfig.LoadAsync(store, http.RequestAborted)).GetProvider(providerId);
        var preset = OidcPresets.Find(providerId)!;
        try
        {
            var discovery = await http.RequestServices.GetRequiredService<OidcHttp>()
                .GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh: false, http.RequestAborted);
            return Results.Redirect(await OidcFlow.StartAsync(http, preset, provider, returnUrl, linkUserId: null,
                new OidcStartOptions(Prompt: "login", AcrValues: secondStep ? OidcAssurance.RetryAcr(provider, discovery) : null,
                    Confirm: SessionConsole.Handle(sessionId), MaxAge: 0, ForSignIns: signIns)));
        }
        catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException or UriFormatException or OidcSignInException
            or OidcConfigurationException or TaskCanceledException && !http.RequestAborted.IsCancellationRequested)
        {
            LogFailed(Logger(http), providerId, exception.Message);
            return Back(returnUrl, "failed");
        }
    }

    /// <summary>The provider's answer to a confirmation this browser started (the callback hands it over once the state checks out).</summary>
    public static async Task<IResult> CompleteAsync(HttpContext http, string providerId, OidcPending pending)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var query = http.Request.Query;
        var returnUrl = pending.ReturnUrl ?? (http.Request.PathBase + "/").ToString();
        var caller = CurrentUser.From(http);
        // Only the session that started it.
        if (caller.Id is not { } userId || caller.SessionId is not { } sessionId || SessionConsole.Handle(sessionId) != pending.Confirm)
        {
            return Results.Redirect(returnUrl);
        }

        if (await MayUseAsync(http, providerId, caller, userId, sessionId, pending.ForSignIns) is not { } secondStep)
        {
            return Back(returnUrl, "unavailable");
        }

        if (query["error"].ToString().Length > 0 || query["code"].ToString() is not { Length: > 0 } code)
        {
            return Back(returnUrl, "cancelled");
        }

        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var provider = config.GetProvider(providerId);
        OidcFlow.Redeemed redeemed;
        try
        {
            redeemed = await OidcFlow.RedeemAsync(http, config, OidcPresets.Find(providerId)!, provider, pending, code);
        }
        catch (OidcSignInException exception)
        {
            LogFailed(Logger(http), providerId, exception.Message);
            return Back(returnUrl, "failed");
        }

        if (secondStep && (!provider.TrustProviderTwoFactor ||
            !OidcAssurance.ProvesSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr)))
        {
            return Back(returnUrl, "mfa");
        }

        var db = services.GetRequiredService<HomePortDb>();
        var session = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => new { s.Created, s.Method }).FirstAsync(cancellationToken);
        var (issuer, subject) = (redeemed.Identity.Issuer, redeemed.Identity.Subject);
        if (!await db.ExternalLogins.AnyAsync(
                l => l.Provider == providerId && l.Issuer == issuer && l.Subject == subject && l.UserId == userId && l.Linked <= session.Created, cancellationToken))
        {
            return Back(returnUrl, "account");
        }

        var info = OidcSessionInfo.From(providerId, redeemed.IdClaims, OidcAssurance.ByProvider, null);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var started = DateTimeOffset.FromUnixTimeMilliseconds(pending.StartedMs);
        // A provider that reports auth_time must show the person signed in just now, not an older sign-in replayed.
        if (info.AuthTime is { } authTime && authTime < (started - Skew).UtcDateTime)
        {
            return Back(returnUrl, "stale");
        }

        var logouts = services.GetRequiredService<OidcRecentLogouts>();
        if (logouts.Has(providerId, info.Sid) || logouts.SubjectEndedSince(providerId, subject, started))
        {
            return Back(returnUrl, "failed");
        }

        if (pending.ForSignIns && await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken) is { } stamp)
        {
            SignInProof.Remember(services, sessionId, stamp);
        }

        var confirmedAt = info.AuthTime is { } at && at < now.UtcDateTime ? at : now.UtcDateTime;
        // A session that signed in there now belongs to the provider session just used, so its logout ends this one too.
        var sid = session.Method == info.Method ? info.Sid : null;
        // Without a second step it only shows who they are, which doesn't confirm a sensitive action.
        await db.Sessions.Where(s => s.Id == sessionId && !s.Revoked).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.ConfirmedProvider, x => secondStep ? providerId : x.ConfirmedProvider)
            .SetProperty(x => x.ConfirmedAt, x => secondStep ? confirmedAt : x.ConfirmedAt)
            .SetProperty(x => x.ProviderSid, x => sid ?? x.ProviderSid), cancellationToken);
        db.AuditLog.Add(new AuditEntry
        {
            Time = now.UtcDateTime,
            UserId = userId,
            Username = caller.Username,
            Action = AuditAction,
            Detail = $"Confirmed it's them with {providerId}",
            SessionId = sessionId,
        });
        await db.SaveChangesAsync(cancellationToken);
        return Results.Redirect(returnUrl);
    }

    // Null when this provider can't confirm it; else whether it has to prove a second step.
    private static async Task<bool?> MayUseAsync(HttpContext http, string providerId, CurrentUser caller, int userId, string sessionId, bool signIns)
    {
        var services = http.RequestServices;
        if (signIns)
        {
            var offer = await SignInProof.OfferAsync(services, caller, http.RequestAborted);
            return offer.Providers.Any(p => p.Id == providerId) ? offer.SecondStep : null;
        }

        var settings = await StepUp.SettingsAsync(services, http.RequestAborted);
        var (_, canConfirm) = await StepUp.SsoAsync(services, userId, sessionId, settings, http.RequestAborted);
        return canConfirm.Any(p => p.Id == providerId) ? true : null;
    }

    private static IResult Back(string returnUrl, string result) =>
        Results.Redirect(QueryHelpers.AddQueryString(returnUrl, ResultParameter, result));

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcConfirm));

    [LoggerMessage(EventId = 416, Level = LogLevel.Warning, Message = "OIDC: confirming with {Provider} failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string provider, string reason);
}
