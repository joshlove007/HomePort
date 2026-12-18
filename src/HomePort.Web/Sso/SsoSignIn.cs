using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Auth;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.Sso;

/// <summary>
/// The sign-in hooks for single sign-on into Jellyfin and Seerr (docs/spec/auth-and-sso.md §7). After a sign-in each
/// enabled app gets its share of 60 seconds; whatever goes wrong is logged and never fails the sign-in. Before a sign-out
/// the cookies are deleted again (the apps' own sessions stay, as in Organizr).
/// </summary>
internal static partial class SsoSignIn
{
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(60);

    public static async Task SignedInAsync(SignInEvent signIn, CancellationToken cancellationToken)
    {
        var http = signIn.Http;
        if (!SsoCookies.CanSet(http))
        {
            return;
        }

        var store = http.RequestServices.GetRequiredService<SettingsStore>();
        var jellyfin = await store.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        var seerr = await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken);
        var enabled = (jellyfin.Enabled ? 1 : 0) + (seerr.Enabled ? 1 : 0);
        if (enabled == 0)
        {
            return;
        }

        var budget = TotalBudget / enabled;
        if (jellyfin.Enabled)
        {
            await RunAsync(signIn, "Jellyfin", budget, token => JellyfinSso.SignInAsync(signIn, jellyfin, token), cancellationToken);
        }

        if (seerr.Enabled)
        {
            await RunAsync(signIn, "Seerr", budget, token => SeerrSso.SignInAsync(signIn, seerr, jellyfin, token), cancellationToken);
        }
    }

    public static async Task SigningOutAsync(HttpContext http, User? user, CancellationToken cancellationToken)
    {
        var store = http.RequestServices.GetRequiredService<SettingsStore>();
        var canSet = SsoCookies.CanSet(http);
        var jellyfinEnabled = canSet && (await store.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken)).Enabled;
        var seerrEnabled = canSet && (await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken)).Enabled;

        // Also when the feature was turned off since: the browser still holds what an earlier sign-in set.
        if (jellyfinEnabled || http.Request.Cookies.ContainsKey(JellyfinSso.CredentialsCookie))
        {
            SsoCookies.Delete(http, JellyfinSso.CredentialsCookie);
        }

        if (seerrEnabled || http.Request.Cookies.ContainsKey(SeerrSso.SessionCookie))
        {
            SsoCookies.Delete(http, SeerrSso.SessionCookie);
        }

        // Organizr also set user-<JellyfinUserId>-<ServerId> for same-origin setups; clear any it left behind.
        foreach (var name in http.Request.Cookies.Keys.Where(IsJellyfinUserCookie).Take(20).ToList())
        {
            SsoCookies.Delete(http, name);
        }
    }

    internal static bool IsJellyfinUserCookie(string name) =>
        name.StartsWith("user-", StringComparison.Ordinal) && name.Length <= 100 && name.Count(c => c == '-') == 2;

    private static async Task RunAsync(SignInEvent signIn, string app, TimeSpan budget, Func<CancellationToken, Task<string>> work, CancellationToken cancellationToken)
    {
        var logger = signIn.Http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SsoSignIn));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
        try
        {
            var outcome = await work(timeout.Token);
            LogDone(logger, app, signIn.User.Id, outcome);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, app, signIn.User.Id, $"no answer within {budget.TotalSeconds:0} seconds");
        }
        catch (IntegrationException exception)
        {
            // The message names the app, the step and the status, never a credential.
            LogFailed(logger, app, signIn.User.Id, exception.Message);
        }
        catch (HttpRequestException exception)
        {
            LogFailed(logger, app, signIn.User.Id, $"{app} couldn't be reached ({exception.HttpRequestError})");
        }
    }

    [LoggerMessage(EventId = 750, Level = LogLevel.Information, Message = "Single sign-on to {App} for user {UserId}: {Outcome}")]
    private static partial void LogDone(ILogger logger, string app, int userId, string outcome);

    [LoggerMessage(EventId = 751, Level = LogLevel.Warning, Message = "Single sign-on to {App} for user {UserId} didn't work: {Reason}. They are signed in to HomePort anyway.")]
    private static partial void LogFailed(ILogger logger, string app, int userId, string reason);
}
