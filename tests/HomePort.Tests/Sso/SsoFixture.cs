using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Auth;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Sso;

/// <summary>
/// HomePort with a cookie domain (<c>.example.test</c>, portal at <c>portal.example.test</c>) whose Jellyfin and Seerr
/// calls go to <see cref="FakeApp"/>s. Shared by one test class, whose tests run one at a time; each test starts with
/// <see cref="ResetAsync"/>.
/// </summary>
public sealed class SsoFixture : IDisposable
{
    public const string CookieDomain = ".example.test";
    public const string PortalHost = "portal.example.test";
    public const string JellyfinUrl = "http://jellyfin.test:8096";
    public const string JellyfinPublicUrl = "https://jellyfin.example.test/";
    public const string SeerrUrl = "http://seerr.test:5055";
    public const string ApiKey = "synthetic-jellyfin-api-key";

    public SsoFixture()
    {
        Factory = new HomePortFactory
        {
            Settings = [("HomePort:CookieDomain", CookieDomain)],
            ConfigureServices = services =>
            {
                Route(services, SsoHttp.Jellyfin, Jellyfin);
                Route(services, SsoHttp.Seerr, Seerr);
            },
        };
    }

    /// <summary>Sends every TLS mode's client of integration <paramref name="name"/> to <paramref name="app"/>.</summary>
    internal static void Route(IServiceCollection services, string name, FakeApp app)
    {
        foreach (var tls in Enum.GetValues<IntegrationTls>())
        {
            Route(services, name, tls, app);
        }
    }

    /// <summary>Sends integration <paramref name="name"/>'s client for one TLS mode to <paramref name="app"/>.</summary>
    internal static void Route(IServiceCollection services, string name, IntegrationTls tls, FakeApp app) =>
        services.AddHttpClient(IntegrationHttp.ClientName(name, tls)).ConfigurePrimaryHttpMessageHandler(() => app);

    public HomePortFactory Factory { get; }

    internal FakeApp Jellyfin { get; } = new();

    internal FakeApp Seerr { get; } = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Forgets earlier requests, answers like a healthy Jellyfin and Seerr, and turns both features off.</summary>
    public async Task ResetAsync()
    {
        Jellyfin.Reset();
        Seerr.Reset();
        var tokens = 0;
        Jellyfin.On("POST /Users/AuthenticateByName", request =>
        {
            using var body = JsonDocument.Parse(request.Body!);
            return body.RootElement.GetProperty("Username").GetString() == "alice" && body.RootElement.GetProperty("Pw").GetString() == "alice-password"
                ? AuthResult("u-alice", "alice", $"token-{Interlocked.Increment(ref tokens)}")
                : FakeApp.Status(HttpStatusCode.Unauthorized);
        });
        Jellyfin.On("GET /Users", request => request.Header("Authorization").Contains($"Token=\"{ApiKey}\"", StringComparison.Ordinal)
            ? FakeApp.Json("""[{"Name":"carol","Id":"u-carol","Policy":{"IsDisabled":true}},{"Name":"Bob","Id":"u-bob","Policy":{"IsDisabled":false}}]""")
            : FakeApp.Status(HttpStatusCode.Unauthorized));
        Jellyfin.On("POST /QuickConnect/Initiate", _ => FakeApp.Json("""{"Code":"123456","Secret":"jellyfin-qc-secret"}"""));
        Jellyfin.On("POST /QuickConnect/Authorize", _ => FakeApp.Json("true"));
        Jellyfin.On("POST /Users/AuthenticateWithQuickConnect", _ => AuthResult("u-bob", "Bob", "token-qc"));

        Seerr.On("GET /api/v1/settings/public", _ => FakeApp.Json("""{"mediaServerType":2}"""));
        Seerr.On("GET /api/v1/status", _ => FakeApp.Json("""{"version":"2.7.0"}"""));
        Seerr.On("POST /api/v1/auth/jellyfin", request => request.Body!.Contains("\"password\":\"alice-password\"", StringComparison.Ordinal)
            ? SeerrSession("s%3Aalice-session.sig%2Fpart")
            : FakeApp.Status(HttpStatusCode.Unauthorized));
        Seerr.On("POST /api/v1/auth/local", request => request.Body!.Contains("\"password\":\"fallback-password\"", StringComparison.Ordinal)
            ? SeerrSession("s%3Afallback-session.sig")
            : FakeApp.Status(HttpStatusCode.Forbidden));
        Seerr.On("POST /api/v1/auth/jellyfin/quickconnect/initiate", _ => FakeApp.Json("""{"code":"654321","secret":"seerr-qc-secret"}"""));
        Seerr.On("POST /api/v1/auth/jellyfin/quickconnect/authenticate", request => request.Body!.Contains("seerr-qc-secret", StringComparison.Ordinal)
            ? SeerrSession("s%3Aqc-session.sig")
            : FakeApp.Status(HttpStatusCode.Forbidden));

        await SaveAsync(new JellyfinSsoSettings { Url = JellyfinUrl, PublicUrl = JellyfinPublicUrl });
        await SaveAsync(new SeerrSsoSettings { Url = SeerrUrl });
        await WithScopeAsync(async services =>
        {
            await services.GetRequiredService<SecretStore>().SetAsync(JellyfinSsoSettings.ApiKeySecret, ApiKey, Ct);
            await services.GetRequiredService<SecretStore>().RemoveAsync(SeerrSsoSettings.FallbackPasswordSecret, Ct);
            return true;
        });
    }

    /// <summary>
    /// Turns on the fake Seerr's CSRF protection as Seerr does it: every answer sets <c>_csrf</c> and <c>XSRF-TOKEN</c>
    /// cookies, and a POST without the first as a cookie and the second (decoded) in <c>X-XSRF-TOKEN</c> gets 403.
    /// </summary>
    internal void EnableSeerrCsrf()
    {
        Seerr.Gate = request =>
            request.Route.StartsWith("GET ", StringComparison.Ordinal) ||
            (request.Header("Cookie") == "_csrf=csrf-secret%2Fabc" && request.Header("X-XSRF-TOKEN") == "csrf-token/xyz=")
                ? null
                : FakeApp.Status(HttpStatusCode.Forbidden);
        // Seerr refuses before it hands out a token, so a refused POST carries no cookies.
        Seerr.After = response =>
        {
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return;
            }

            response.Headers.Add("Set-Cookie", "_csrf=csrf-secret%2Fabc; Path=/; HttpOnly; SameSite=Strict");
            response.Headers.Add("Set-Cookie", "XSRF-TOKEN=csrf-token%2Fxyz%3D; Path=/; SameSite=Strict");
        };
    }

    internal Task SaveAsync(JellyfinSsoSettings settings) => WithScopeAsync(async services =>
    {
        await services.GetRequiredService<SettingsStore>().SaveAsync(JellyfinSsoSettings.Section, settings, Ct);
        return true;
    });

    internal Task SaveAsync(SeerrSsoSettings settings) => WithScopeAsync(async services =>
    {
        await services.GetRequiredService<SettingsStore>().SaveAsync(SeerrSsoSettings.Section, settings, Ct);
        return true;
    });

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public async Task<User> AddUserAsync(string username, string? password = null, int groupId = GroupLevels.User, string? email = null)
    {
        var user = new User { Username = username, Email = email, GroupId = groupId, Created = DateTime.UtcNow };
        if (password is not null)
        {
            user.PasswordHash = LocalPasswords.Hash(user, password);
        }

        await Factory.UpdateAsync(async db =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });
        return user;
    }

    /// <summary>A browser on the portal's https address.</summary>
    public HttpClient Browser() =>
        Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri($"https://{PortalHost}") });

    /// <summary>A browser on the portal's address with a fresh session for <paramref name="user"/>.</summary>
    public async Task<HttpClient> SignedInBrowserAsync(User user)
    {
        var client = Browser();
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>The caller as an admin page would have them, with their newest session.</summary>
    internal async Task<CurrentUser> CallerAsync(User user)
    {
        using var client = await SignedInBrowserAsync(user);
        var sessionId = await WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Sessions
            .Where(s => s.UserId == user.Id).OrderByDescending(s => s.Created).Select(s => s.Id).FirstAsync(Ct));
        return new CurrentUser(user.Id, user.Username, user.GroupId, sessionId);
    }

    /// <summary>A request on the portal host as the sign-in hooks see it.</summary>
    public static DefaultHttpContext HttpContextFor(IServiceProvider services)
    {
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString(PortalHost);
        http.Request.Headers.UserAgent = "SyntheticBrowser/1.0";
        http.Connection.RemoteIpAddress = IPAddress.Parse("10.9.8.7");
        return http;
    }

    public void Dispose() => Factory.Dispose();

    private static HttpResponseMessage AuthResult(string userId, string name, string token) =>
        FakeApp.Json($$"""{"SessionInfo":{},"User":{"Policy":{"IsAdministrator":false},"Id":"{{userId}}","Name":"{{name}}"},"AccessToken":"{{token}}","ServerId":"server-1"}""");

    internal static HttpResponseMessage SeerrSession(string cookieValue)
    {
        var response = FakeApp.Json("""{"id":1}""");
        response.Headers.Add("Set-Cookie", $"connect.sid={cookieValue}; Path=/; Expires=Wed, 01 Jan 2031 00:00:00 GMT; HttpOnly");
        return response;
    }
}
