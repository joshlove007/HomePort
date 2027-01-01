using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// "Use SHIP's second step instead" on the page that asks for a HomePort code after signing in with SHIP
/// (<see cref="OidcTwoStep"/>), for somebody who lost their authenticator app but has a second step in SHIP. SHIP is asked
/// to sign them in again with one, and only a fresh answer about the same person that proves it gets them in. Everything
/// else ends on a page that says what's left. The waiting code step and the count of wrong codes stay as they are.
/// </summary>
internal static partial class OidcShipStep
{
    /// <summary>Under the sign-in page, where the cookie that names the waiting code step is sent.</summary>
    public const string Path = "/signin/ship-second-step";

    // SHIP down shouldn't keep somebody waiting for the page that says what else there is.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private static readonly object AnswerKey = new();

    private const string CodePage = AuthSetup.SignInPath + "?" + OidcTwoStep.QueryFlag + "=1";

    private const string Unreachable = "SHIP can't be reached right now.";

    private const string NotSetUp = "SHIP isn't set up right for HomePort. Ask an Admin to look in HomePort's log.";

    private const string CantAsk = "This SHIP can't be asked for a second step. Updating SHIP can fix that.";

    /// <summary>Whether SHIP's second step could stand in for the code <paramref name="entry"/> waits for: HomePort follows the SHIP they signed in with.</summary>
    public static async Task<bool> IsOfferedAsync(HomePortDb db, TwoFactorPending.Entry entry, CancellationToken cancellationToken) =>
        OidcSessionInfo.ProviderOf(entry.Method) is { } providerId && (await ShipMode.ProviderIdsAsync(db, cancellationToken)).Contains(providerId);

    public static async Task<IResult> StartAsync(HttpContext http)
    {
        var services = http.RequestServices;
        var cancellationToken = http.RequestAborted;
        var db = services.GetRequiredService<HomePortDb>();
        if (OidcTwoStep.PendingKey(http) is not { } key || services.GetRequiredService<TwoFactorPending>().Get(key) is not { } entry ||
            !await IsOfferedAsync(db, entry, cancellationToken))
        {
            // Too late, or it was never theirs: signing in starts over.
            return Results.Redirect(http.Request.PathBase + AuthSetup.SignInPath);
        }

        var providerId = OidcSessionInfo.ProviderOf(entry.Method)!;
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        if (!config.IsUsable(providerId))
        {
            return Results.Redirect(http.Request.PathBase + AuthSetup.SignInPath);
        }

        var (preset, provider) = (OidcPresets.Find(providerId)!, config.GetProvider(providerId));
        try
        {
            await ShipMode.UseSecondStepAcrAsync(db, providerId, provider, cancellationToken);
            // Read again now: the sign-in a moment ago saved it, but SHIP may be down since, or updated because of this.
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            patience.CancelAfter(Patience);
            var discovery = await services.GetRequiredService<OidcHttp>().GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh: true, patience.Token);
            return OidcAssurance.RetryAcr(provider, discovery) is { } acr
                ? Results.Redirect(await OidcFlow.StartAsync(http, preset, provider, entry.ReturnUrl, linkUserId: null,
                    new OidcStartOptions(Prompt: "login", AcrValues: acr, Retried: true, MaxAge: 0, SecondStepFor: entry.UserId, SecondStepKey: key)))
                : Page(http, CantAsk, key);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or UriFormatException or OidcSignInException
            or OidcConfigurationException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogFailed(Logger(http), providerId, exception.Message);
            return Page(http, OidcErrors.NoAnswer(exception, new("SHIP", Ship: true)) is OidcProviderUnreachableException ? Unreachable : NotSetUp, key);
        }
    }

    /// <summary>
    /// Whether SHIP's answer is about account <paramref name="userId"/>, fresh, and proves a second step. With the answer when
    /// only its time was wrong.
    /// </summary>
    public static async Task<(bool Proved, OidcSessionInfo? Answer)> CheckAsync(
        HomePortDb db, OidcPending pending, int userId, User? user, OidcProviderSettings provider, OidcFlow.Redeemed redeemed, DateTime now, CancellationToken cancellationToken)
    {
        if (user?.Id != userId || !await ShipMode.IsShipAsync(db, pending.Provider, redeemed.Identity.Issuer, cancellationToken))
        {
            return (false, null);
        }

        await ShipMode.UseSecondStepAcrAsync(db, pending.Provider, provider, cancellationToken);
        // This stands in for the HomePort code, so it has to be certain that they signed in just now: asked with max_age, SHIP
        // always says when (auth_time), and an answer that doesn't, or dates it before this began or in the future, isn't good enough.
        var answer = OidcSessionInfo.From(pending.Provider, redeemed.IdClaims, null, null, now);
        return OidcAssurance.ProvesSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr)
            ? (answer.AuthTime >= (DateTimeOffset.FromUnixTimeMilliseconds(pending.StartedMs) - OidcConfirm.Skew).UtcDateTime, answer)
            : (false, null);
    }

    /// <summary>SHIP said no, or its answer didn't prove it. Its own <paramref name="reason"/> comes from the address, so only the log has it.</summary>
    /// <param name="clock">Its answer was good, but its clock and HomePort's don't agree.</param>
    public static IResult Refused(HttpContext http, OidcPending pending, string? reason, bool clock = false)
    {
        var error = http.Request.Query["error"].ToString();
        LogFailed(Logger(http), pending.Provider, $"no second step was confirmed for the person who was asked for their HomePort code. {OidcErrors.ForLog(error, reason)}".TrimEnd());
        if (clock)
        {
            return Page(http, "SHIP's clock and HomePort's don't agree, so HomePort can't tell whether you signed in just now. Ask an Admin to check the clock on both servers.", pending.SecondStepKey);
        }

        return Page(http, error is "temporarily_unavailable" or "server_error"
            ? OidcErrors.Answered(OidcErrorPlace.Callback, new("SHIP", Ship: true), error, null).Message
            : "SHIP didn't confirm a second step for the account you're signing in to.", pending.SecondStepKey);
    }

    /// <summary>Remembers for this request that it's the answer to <paramref name="pending"/>, for <see cref="Failed"/>.</summary>
    public static void Answer(HttpContext http, OidcPending pending) => http.Items[AnswerKey] = pending;

    public static OidcPending? Answered(HttpContext http) => http.Items[AnswerKey] as OidcPending;

    /// <summary>The answer couldn't be used: SHIP went down, it came too late, or it's about somebody HomePort doesn't let in.</summary>
    public static IResult Failed(HttpContext http, OidcPending pending, OidcSignInException exception) => Page(http,
        exception is OidcProviderUnreachableException ? Unreachable : $"The sign-in at SHIP didn't work here: \"{exception.Message}\" Check that you chose your own account there.",
        pending.SecondStepKey);

    // Back to the code while it still waits; after that, signing in starts over.
    private static IResult Page(HttpContext http, string what, string? key)
    {
        var waits = http.RequestServices.GetRequiredService<TwoFactorPending>().Get(key) is not null;
        return OidcErrors.Page(http,
            what + " You can still enter one of your HomePort recovery codes in place of the code, or ask another Admin to help. If you run this HomePort, the Local account gets you in too.",
            retry: waits ? CodePage : null, retryText: waits ? "Back to the code" : "Sign in again");
    }

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcShipStep));

    [LoggerMessage(EventId = 418, Level = LogLevel.Warning, Message = "Asking {Provider} for a second step in place of a HomePort code failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string provider, string reason);
}
