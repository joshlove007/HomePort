using System.Data;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Users;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// "Confirm with &lt;provider&gt;" for a sensitive action: the signed-in person signs in at the provider again
/// (<c>prompt=login</c>, <c>max_age=0</c>), and only if it comes back as an identity already theirs, with a second
/// step where that's asked for, does it count for this session (<see cref="SignInProof.RememberAsync"/>). It never signs anyone in, links anything or
/// changes groups. The outcome travels back to the page in <c>?confirm=</c>. Admin pages open it in a small window that ends on
/// <see cref="DonePath"/>, so what's half filled in stays; that page tells them it's done (js/confirm-done.js) and closes.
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
    internal static readonly TimeSpan Skew = TimeSpan.FromMinutes(2);

    public static string Url(string providerId, string returnUrl) =>
        QueryHelpers.AddQueryString($"oidc/{providerId}/confirm", "rd", returnUrl);

    /// <summary>As <see cref="Url"/>, where any provider that's already linked will do (<see cref="SignInProof"/>), with a second step if they have one.</summary>
    public static string SignInsUrl(string providerId, string returnUrl) =>
        QueryHelpers.AddQueryString(Url(providerId, returnUrl), SignInsParameter, "1");

    public const string SignInsParameter = "signins";

    /// <summary>Where two-factor sign-in is set up on the account page.</summary>
    public const string SignInsPage = "/account/security?homeport-2fa=1#security-2fa";

    /// <summary>
    /// <see cref="DonePath"/> for the form <paramref name="page"/> (an id it made up), which hears how it went there, with
    /// what "Try again" needs. Starts with the path base.
    /// </summary>
    public static string DoneUrl(string pathBase, string providerId, string? page) =>
        QueryHelpers.AddQueryString(pathBase + DonePath, new Dictionary<string, string?> { ["provider"] = providerId, ["page"] = page });

    /// <summary>What to tell the person when it didn't work.</summary>
    public static string Words(string result) => result switch
    {
        "mfa" => "Your provider didn't confirm a second step. Turn on two-step verification there, or use a HomePort code.",
        "unclear" => "Your provider didn't say clearly that you used a second step, so HomePort can't count it here. Confirm another way, or set up two-factor sign-in in HomePort under Account > Security.",
        "account" => "That was a different account from the one you signed in to HomePort with, or it was linked after you signed in.",
        "stale" => "Your provider didn't ask you to sign in again. Try once more.",
        "clock" => "Your provider's clock and HomePort's don't agree, so HomePort can't tell whether you signed in just now. Ask an Admin to check the clock on both servers.",
        "changed" => OidcConnection.ChangedMeanwhile,
        "cancelled" => "Confirming was cancelled.",
        "down" => "Your provider can't do this right now. Try again in a moment.",
        "unavailable" => "That sign-in can't confirm this.",
        "expired" => "Confirming took longer than 10 minutes. Try again.",
        _ => "Confirming didn't work. Try again.",
    };

    /// <summary>The last page of a confirmation in a new tab.</summary>
    /// <remarks>Everything here comes from the address: it only picks HomePort's own words, and which form is told to look again.</remarks>
    public static IResult DonePage(HttpContext http, string? result, string? page, string? providerId)
    {
        page = page is not null && PageId().IsMatch(page) ? page : null;
        if (result == Done)
        {
            return OidcErrors.ConfirmedPage("Confirmed", "It's you", "Close this window and carry on where you were.", retry: null, failed: false, Done, page);
        }

        // Asking again wouldn't help where this sign-in can't confirm at all.
        var retry = result != "unavailable" && providerId is not null && OidcPresets.Find(providerId) is { } preset
            ? "/" + Url(preset.Id, DoneUrl(http.Request.PathBase, preset.Id, page))
            : null;
        return OidcErrors.ConfirmedPage("Not confirmed", "That didn't work", $"{Words(result ?? string.Empty)} Or close this window to go back to where you were.",
            retry, failed: true, result ?? "failed", page);
    }

    /// <summary>
    /// An answer this browser no longer remembers starting: nothing is confirmed, and no form can be named. One for linking
    /// or unlinking (<paramref name="signIns"/>) started on the account page, in the same tab, so it goes back there.
    /// </summary>
    public static IResult Lost(HttpContext http, string providerId, bool signIns) =>
        Back(signIns ? AccountLinkEndpoints.PageWith(http.Request.PathBase) : DoneUrl(http.Request.PathBase, providerId, null), "failed");

    /// <summary>An answer that came too late or was already used: back to the page, in the session that asked, with nothing changed.</summary>
    public static IResult Unfinished(HttpContext http, OidcPending pending, bool expired)
    {
        var returnUrl = pending.ReturnUrl ?? (http.Request.PathBase + "/").ToString();
        return CurrentUser.From(http).SessionId is { } sessionId && SessionConsole.Handle(sessionId) == pending.Confirm
            ? Back(returnUrl, expired ? "expired" : "failed")
            : Results.Redirect(returnUrl);
    }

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
            await ShipDirectory.ShipMode.UseSecondStepAcrAsync(http.RequestServices.GetRequiredService<HomePortDb>(), providerId, provider, http.RequestAborted);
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
            return Back(returnUrl, exception is OidcProviderUnreachableException || OidcErrors.NoAnswer(exception, OidcSender.Unknown) is OidcProviderUnreachableException ? "down" : "failed");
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

        var db = services.GetRequiredService<HomePortDb>();
        var snapshot = await OidcSnapshot.ReadAsync(services, providerId, cancellationToken);
        var config = snapshot.Config;
        var provider = config.GetProvider(providerId);
        var preset = OidcPresets.Find(providerId)!;
        if (query["error"].ToString() is { Length: > 0 } error)
        {
            var refused = OidcErrors.Answered(OidcErrorPlace.Callback, await OidcRefusals.WhoAsync(http, config, preset, provider), error, query["error_description"]);
            LogFailed(Logger(http), providerId, refused.LogText);
            // SHIP says why: this person has no second step there. Without a reason they just went back.
            var noSecondStep = secondStep && error == "access_denied" && !string.IsNullOrWhiteSpace(query["error_description"]) &&
                               (await ShipDirectory.ShipMode.ProviderIdsAsync(db, cancellationToken)).Contains(providerId);
            return Back(returnUrl, noSecondStep ? "mfa" : refused is OidcProviderUnreachableException ? "down" : refused.StopsEverybody ? "failed" : "cancelled");
        }

        if (query["code"].ToString() is not { Length: > 0 } code)
        {
            return Back(returnUrl, "cancelled");
        }

        OidcFlow.Redeemed redeemed;
        try
        {
            redeemed = await OidcFlow.RedeemAsync(http, snapshot, preset, provider, pending, code);
        }
        catch (OidcSignInException exception)
        {
            LogFailed(Logger(http), providerId, exception.LogText);
            return Back(returnUrl, exception is OidcConnectionChangedException ? "changed" : exception is OidcProviderUnreachableException ? "down" : "failed");
        }

        await ShipDirectory.ShipMode.UseSecondStepAcrAsync(db, providerId, provider, cancellationToken);
        var tokenIssuer = redeemed.Identity.Issuer;
        if (secondStep && (!await ShipDirectory.ShipMode.SecondStepCountsAsync(db, providerId, tokenIssuer, provider, cancellationToken) ||
            !OidcAssurance.ProvesSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr)))
        {
            return Back(returnUrl, "mfa");
        }

        // While HomePort follows SHIP, nobody else says who somebody is, also where a second step isn't asked for.
        var following = await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken);
        if (following && !await ShipDirectory.ShipMode.IsShipAsync(db, providerId, tokenIssuer, cancellationToken))
        {
            return Back(returnUrl, "unavailable");
        }

        var session = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => new { s.Created, s.Method }).FirstAsync(cancellationToken);
        var (issuer, subject) = (redeemed.Identity.Issuer, redeemed.Identity.Subject);
        if (!await db.ExternalLogins.AnyAsync(
                l => l.Provider == providerId && l.Issuer == issuer && l.Subject == subject && l.UserId == userId && l.Linked <= session.Created, cancellationToken))
        {
            return Back(returnUrl, "account");
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var info = OidcSessionInfo.From(providerId, redeemed.IdClaims, OidcAssurance.ByProvider, null, now.UtcDateTime);
        var started = DateTimeOffset.FromUnixTimeMilliseconds(pending.StartedMs);
        var times = services.GetRequiredService<OidcSignInTimes>();
        // A provider that reports auth_time must show the person signed in just now, not an older sign-in replayed. SHIP always
        // reports it, so the one HomePort follows has to; others may leave it out.
        if (info.AuthTime is { } authTime ? authTime < (started - Skew).UtcDateTime : following)
        {
            var clock = OidcSignInTimes.ClockFault(preset, info, started, now);
            await times.NoteAsync(preset, provider, clock ?? info.TimeFault, OidcAnswer.Refused, cancellationToken);
            return Back(returnUrl, clock is null ? "stale" : "clock");
        }

        var logouts = services.GetRequiredService<OidcRecentLogouts>();
        if (logouts.Has(providerId, info.Sid) || logouts.SubjectEndedSince(providerId, subject, started))
        {
            return Back(returnUrl, "failed");
        }

        await times.NoteAsync(preset, provider, info.TimeFault, OidcAnswer.Confirmed, cancellationToken);
        var confirmedAt = info.AuthTime is { } at && at < now.UtcDateTime ? at : now.UtcDateTime;
        // All of it in one write, which only counts while the provider is still the one that answered.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        if (!await OidcConnection.IsStillAsync(db, providerId, snapshot.Connection, cancellationToken))
        {
            return Back(returnUrl, "changed");
        }

        // A session that signed in there now belongs to the provider session just used, so its logout ends this one too.
        var sid = session.Method == info.Method ? info.Sid : null;
        await db.Sessions.Where(s => s.Id == sessionId && !s.Revoked)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProviderSid, x => sid ?? x.ProviderSid), cancellationToken);
        var done = returnUrl.Split('?')[0] == http.Request.PathBase + DonePath;
        var forOwn = pending.ForSignIns && !done;
        if (secondStep && !OidcAssurance.SaysSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr))
        {
            await SignInProof.RememberUnclearAsync(services, caller, providerId, issuer, forOwn, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return forOwn ? Results.Redirect(returnUrl) : Back(returnUrl, "unclear");
        }

        await SignInProof.RememberAsync(services, caller, providerId, issuer, secondStep, confirmedAt, forOwn, cancellationToken);
        db.AuditLog.Add(new AuditEntry
        {
            Time = now.UtcDateTime,
            UserId = userId,
            Username = caller.Username,
            Action = AuditAction,
            Detail = $"Confirmed it's them with {providerId}{OidcSignInTimes.AuditNote(info.TimeFault)}",
            SessionId = sessionId,
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return done ? Back(returnUrl, Done) : Results.Redirect(returnUrl);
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
        return (await StepUp.SecondStepProvidersAsync(services, userId, sessionId, settings, http.RequestAborted)).Any(p => p.Id == providerId) ? true : null;
    }

    private static IResult Back(string returnUrl, string result) =>
        Results.Redirect(QueryHelpers.AddQueryString(returnUrl, ResultParameter, result));

    [GeneratedRegex("^[0-9a-f]{1,32}$")]
    private static partial Regex PageId();

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcConfirm));

    [LoggerMessage(EventId = 416, Level = LogLevel.Warning, Message = "OIDC: confirming with {Provider} failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string provider, string reason);
}
