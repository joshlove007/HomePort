using HomePort.Data;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// "Confirm with &lt;provider&gt;" for a sensitive action: the signed-in person signs in at the provider again
/// (<c>prompt=login</c>, <c>max_age=0</c>), and only if it comes back as an identity already theirs, with a second
/// step, is this session's proof updated (<see cref="Session.ConfirmedAt"/>). It never signs anyone in, links anything or
/// changes groups. The outcome travels back to the page in <c>?confirm=</c>. Admin pages open it in a new tab that ends on
/// <see cref="DonePath"/>, so what's half filled in stays; that page tells them it's done (js/confirm-done.js).
/// </summary>
internal static partial class OidcConfirm
{
    public const string Path = "/oidc/{provider}/confirm";

    public const string ResultParameter = "confirm";

    /// <summary>Where a confirmation opened in a new tab ends.</summary>
    public const string DonePath = "/oidc/confirmed";

    /// <summary>The result <see cref="DonePath"/> gets when it worked; other pages come back without one then.</summary>
    public const string Done = "ok";

    public const string AuditAction = "stepup.confirm";

    // As the ID token checks allow.
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(2);

    public static string Url(string providerId, string returnUrl) =>
        QueryHelpers.AddQueryString($"oidc/{providerId}/confirm", "rd", returnUrl);

    /// <summary>What to tell the person when it didn't work.</summary>
    public static string Words(string result) => result switch
    {
        "mfa" => "Your provider didn't confirm a second step. Turn on two-step verification there, or use a HomePort code.",
        "account" => "That was a different account from the one you signed in to HomePort with, or it was linked after you signed in.",
        "stale" => "Your provider didn't ask you to sign in again. Try once more.",
        "cancelled" => "Confirming was cancelled.",
        "unavailable" => "That sign-in can't confirm this.",
        "expired" => "Confirming took longer than 10 minutes. Try again.",
        _ => "Confirming didn't work. Try again.",
    };

    /// <summary>The last page of a confirmation in a new tab.</summary>
    public static IResult DonePage(string? result) => result == Done
        ? OidcErrors.ConfirmedPage("Confirmed", "It's you", "Close this tab and carry on where you were.", failed: false, Done)
        : OidcErrors.ConfirmedPage("Not confirmed", "That didn't work", $"{Words(result ?? string.Empty)} Close this tab to go back to where you were.", failed: true, result ?? "failed");

    /// <summary>An answer that came too late or was already used: back to the page, in the session that asked, with nothing changed.</summary>
    public static IResult Unfinished(HttpContext http, OidcPending pending, bool expired)
    {
        var returnUrl = pending.ReturnUrl ?? (http.Request.PathBase + "/").ToString();
        return CurrentUser.From(http).SessionId is { } sessionId && SessionConsole.Handle(sessionId) == pending.Confirm
            ? Back(returnUrl, expired ? "expired" : "failed")
            : Results.Redirect(returnUrl);
    }

    public static async Task<IResult> StartAsync(HttpContext http, string providerId, string? rd)
    {
        var returnUrl = OidcFlow.IsLocalPath(rd) && ReturnUrls.IsPage(http.Request, rd!) ? rd! : (http.Request.PathBase + "/").ToString();
        var caller = CurrentUser.From(http);
        if (caller.Id is not { } userId || caller.SessionId is not { } sessionId || !await MayUseAsync(http, providerId, userId, sessionId))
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
                new OidcStartOptions(Prompt: "login", AcrValues: OidcAssurance.RetryAcr(provider, discovery),
                    Confirm: SessionConsole.Handle(sessionId), MaxAge: 0)));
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

        if (!await MayUseAsync(http, providerId, userId, sessionId))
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

        if (!provider.TrustProviderTwoFactor ||
            !OidcAssurance.ProvesSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr))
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

        var confirmedAt = info.AuthTime is { } at && at < now.UtcDateTime ? at : now.UtcDateTime;
        // A session that signed in there now belongs to the provider session just used, so its logout ends this one too.
        var sid = session.Method == info.Method ? info.Sid : null;
        await db.Sessions.Where(s => s.Id == sessionId && !s.Revoked).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.ConfirmedProvider, providerId)
            .SetProperty(x => x.ConfirmedAt, confirmedAt)
            .SetProperty(x => x.ProviderSid, x => sid ?? x.ProviderSid), cancellationToken);
        db.AuditLog.Add(new AuditEntry
        {
            Time = now.UtcDateTime,
            UserId = userId,
            Username = caller.Username,
            Action = AuditAction,
            Detail = $"Confirmed it's them with {providerId}{(info.AuthTime is null ? " (it didn't say when they signed in there)" : null)}",
            SessionId = sessionId,
        });
        await db.SaveChangesAsync(cancellationToken);
        return returnUrl == http.Request.PathBase + DonePath ? Back(returnUrl, Done) : Results.Redirect(returnUrl);
    }

    private static async Task<bool> MayUseAsync(HttpContext http, string providerId, int userId, string sessionId)
    {
        var services = http.RequestServices;
        var settings = await StepUp.SettingsAsync(services, http.RequestAborted);
        var (_, canConfirm) = await StepUp.SsoAsync(services, userId, sessionId, settings, http.RequestAborted);
        return canConfirm.Any(p => p.Id == providerId);
    }

    private static IResult Back(string returnUrl, string result) =>
        Results.Redirect(QueryHelpers.AddQueryString(returnUrl, ResultParameter, result));

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcConfirm));

    [LoggerMessage(EventId = 416, Level = LogLevel.Warning, Message = "OIDC: confirming with {Provider} failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string provider, string reason);
}
