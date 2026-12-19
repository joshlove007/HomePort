using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Auth;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;

namespace HomePort.Web.Sso;

/// <summary>
/// The sign-in hooks for single sign-on into Jellyfin and Seerr (docs/spec/auth-and-sso.md §7). After a sign-in each
/// enabled app gets its share of 60 seconds; whatever goes wrong is logged and never fails the sign-in. Before a sign-out
/// the cookies are deleted again (the apps' own sessions stay, as in Organizr), and <see cref="ClearStaleCookiesAsync"/>
/// deletes them from browsers whose HomePort session ended some other way.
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
        // Whatever an earlier sign-in in this browser left must not outlive this one, also when this one skips or fails,
        // so both go before either app is asked. Each step then handles its own failures, so one never skips the other.
        if (jellyfin.Enabled)
        {
            SsoCookies.DeleteIfPresent(http, JellyfinSso.CredentialsCookie);
            SsoCookies.DeleteIfPresent(http, JellyfinHandoff.Cookie);
        }

        if (seerr.Enabled)
        {
            SsoCookies.DeleteIfPresent(http, SeerrSso.SessionCookie);
        }

        if (jellyfin.Enabled)
        {
            await RunAsync(signIn, "Jellyfin", budget, token => JellyfinSso.SignInAsync(signIn, jellyfin, token), cancellationToken);
        }

        if (seerr.Enabled)
        {
            await RunAsync(signIn, "Seerr", budget, token => SeerrSso.SignInAsync(signIn, seerr, jellyfin, token), cancellationToken);
        }
    }

    /// <summary>
    /// Middleware: deletes <c>jellyfin_credentials</c>, Jellyfin's gate hand-off and <c>connect.sid</c> from a browser that has no valid HomePort
    /// session (it ended without a sign-out: expired, revoked, the account blocked) or whose feature is off, so a session
    /// handed to Jellyfin or Seerr never outlives the HomePort one. Settings are only read when such a cookie arrives.
    /// </summary>
    public static async Task ClearStaleCookiesAsync(HttpContext http, RequestDelegate next)
    {
        var hasJellyfin = http.Request.Cookies.ContainsKey(JellyfinSso.CredentialsCookie) || http.Request.Cookies.ContainsKey(JellyfinHandoff.Cookie);
        var hasSeerr = http.Request.Cookies.ContainsKey(SeerrSso.SessionCookie);
        if (hasJellyfin || hasSeerr)
        {
            var mayKeep = CurrentUser.From(http).IsSignedIn && SsoCookies.CanSet(http);
            var store = http.RequestServices.GetRequiredService<SettingsStore>();
            if (hasJellyfin && !(mayKeep && (await store.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, http.RequestAborted)).Enabled))
            {
                SsoCookies.DeleteIfPresent(http, JellyfinSso.CredentialsCookie);
                SsoCookies.DeleteIfPresent(http, JellyfinHandoff.Cookie);
            }

            if (hasSeerr && !(mayKeep && (await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, http.RequestAborted)).Enabled))
            {
                SsoCookies.DeleteIfPresent(http, SeerrSso.SessionCookie);
            }
        }

        await next(http);
    }

    public static async Task SigningOutAsync(HttpContext http, User? user, CancellationToken cancellationToken)
    {
        var store = http.RequestServices.GetRequiredService<SettingsStore>();
        var canSet = SsoCookies.CanSet(http);
        var jellyfinEnabled = canSet && (await store.GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken)).Enabled;
        var seerrEnabled = canSet && (await store.GetAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, cancellationToken)).Enabled;

        // Also when the feature was turned off since: the browser still holds what an earlier sign-in set.
        ClearOnSignOut(http, JellyfinSso.CredentialsCookie, jellyfinEnabled);
        SsoCookies.DeleteIfPresent(http, JellyfinHandoff.Cookie);
        ClearOnSignOut(http, SeerrSso.SessionCookie, seerrEnabled);

        // Organizr also set user-<JellyfinUserId>-<ServerId> for same-origin setups; clear any it left behind.
        foreach (var name in http.Request.Cookies.Keys.Where(IsJellyfinUserCookie).Take(20).ToList())
        {
            SsoCookies.Delete(http, name);
        }
    }

    private static void ClearOnSignOut(HttpContext http, string name, bool enabled)
    {
        if (http.Request.Cookies.ContainsKey(name))
        {
            SsoCookies.DeleteIfPresent(http, name);
        }
        else if (enabled)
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
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Anything else (an unreadable key file, a bug) still mustn't cost the person the other app or their sign-in.
            LogUnexpected(logger, exception, app, signIn.User.Id);
        }
    }

    [LoggerMessage(EventId = 750, Level = LogLevel.Information, Message = "Single sign-on to {App} for user {UserId}: {Outcome}")]
    private static partial void LogDone(ILogger logger, string app, int userId, string outcome);

    [LoggerMessage(EventId = 751, Level = LogLevel.Warning, Message = "Single sign-on to {App} for user {UserId} didn't work: {Reason}. They are signed in to HomePort anyway.")]
    private static partial void LogFailed(ILogger logger, string app, int userId, string reason);

    [LoggerMessage(EventId = 752, Level = LogLevel.Error, Message = "Single sign-on to {App} for user {UserId} failed unexpectedly. They are signed in to HomePort anyway.")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, string app, int userId);
}
