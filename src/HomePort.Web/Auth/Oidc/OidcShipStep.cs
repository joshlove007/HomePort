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

    private const string CodePage = AuthSetup.SignInPath + "?" + OidcTwoStep.QueryFlag + "=1";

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
            async Task<string?> AcrAsync(bool fresh) => OidcAssurance.RetryAcr(provider,
                await services.GetRequiredService<OidcHttp>().GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh, cancellationToken));
            // Fresh when it can't: SHIP may have been updated since because of this.
            return (await AcrAsync(fresh: false) ?? await AcrAsync(fresh: true)) is { } acr
                ? Results.Redirect(await OidcFlow.StartAsync(http, preset, provider, entry.ReturnUrl, linkUserId: null,
                    new OidcStartOptions(Prompt: "login", AcrValues: acr, Retried: true, MaxAge: 0, SecondStepFor: entry.UserId, SecondStepKey: key)))
                : Page(http, CantAsk);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or UriFormatException or OidcSignInException
            or OidcConfigurationException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            LogFailed(Logger(http), providerId, exception.Message);
            return Page(http, "SHIP can't be reached right now.");
        }
    }

    /// <summary>Whether SHIP's answer is about account <paramref name="userId"/>, fresh, and proves a second step.</summary>
    public static async Task<bool> IsProvedAsync(
        HomePortDb db, OidcPending pending, int userId, User? user, OidcProviderSettings provider, OidcFlow.Redeemed redeemed, CancellationToken cancellationToken)
    {
        if (user?.Id != userId || !await ShipMode.IsShipAsync(db, pending.Provider, redeemed.Identity.Issuer, cancellationToken))
        {
            return false;
        }

        await ShipMode.UseSecondStepAcrAsync(db, pending.Provider, provider, cancellationToken);
        // As for confirming a sensitive action (OidcConfirm): a sign-in SHIP dates before this began isn't an answer to it.
        var signedInAt = OidcSessionInfo.From(pending.Provider, redeemed.IdClaims, null, null).AuthTime;
        return OidcAssurance.ProvesSecondFactor(OidcAssurance.Amr(redeemed.IdClaims), OidcHttp.StringOf(redeemed.IdClaims, "acr"), provider.TwoFactorAcr) &&
            (signedInAt is null || signedInAt >= (DateTimeOffset.FromUnixTimeMilliseconds(pending.StartedMs) - OidcConfirm.Skew).UtcDateTime);
    }

    /// <summary>SHIP said no, with its own <paramref name="reason"/> when it gave one, or its answer didn't prove it.</summary>
    public static IResult Refused(HttpContext http, string providerId, string? reason)
    {
        LogFailed(Logger(http), providerId, "no second step was confirmed for the person who was asked for their HomePort code");
        return Page(http, "SHIP didn't confirm a second step for the account you're signing in to." + (string.IsNullOrWhiteSpace(reason) ? null : $" SHIP says: \"{reason.Trim()}\""));
    }

    private static IResult Page(HttpContext http, string what) => OidcErrors.Page(http,
        what + " You can still enter one of your HomePort recovery codes in place of the code, or ask another Admin to help. If you run this HomePort, the Local account gets you in too.",
        retry: CodePage, retryText: "Back to the code");

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcShipStep));

    [LoggerMessage(EventId = 418, Level = LogLevel.Warning, Message = "Asking {Provider} for a second step in place of a HomePort code failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string provider, string reason);
}
