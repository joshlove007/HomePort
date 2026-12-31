using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HomePort.Tests;

/// <summary>
/// An https public address behind a proxy that doesn't say the browser used https, or that HomePort doesn't trust: every
/// request looks like plain http. People stay signed in, with the cookies they have, also after an update.
/// </summary>
public sealed class ProxyWithoutSchemeTests
{
    private const string Password = "Correct-horse-1";
    private const string Public = "portal.example.test";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    // The browser's host passed on, or a name inside the network instead of it.
    [InlineData(Public, false, "__Host-homeport_session", ".example.test")]
    [InlineData(Public, true, "__Host-homeport_session", ".example.test")]
    [InlineData(Public, false, "__Host-homeport_session", null)]
    [InlineData("homeport", false, "homeport_session", ".example.test")]
    [InlineData("homeport", true, "homeport_session", ".example.test")]
    [InlineData("homeport", false, "homeport_session", null)]
    public async Task People_stay_signed_in_and_keep_their_cookies(string host, bool untrustedProxy, string sessionName, string? cookieDomain)
    {
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://" + Public), ("HomePort:AdditionalHosts:0", "homeport"),
                .. cookieDomain is null ? [] : new[] { ("HomePort:CookieDomain", cookieDomain) }],
        };
        await factory.UpdateAsync(async db =>
        {
            var user = new User { Username = "behind", GroupId = GroupLevels.User, Created = DateTime.UtcNow };
            user.PasswordHash = LocalPasswords.Hash(user, Password);
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://" + host), AllowAutoRedirect = false, HandleCookies = false });

        using var form = new FormUrlEncodedContent([new("username", "behind"), new("password", Password)]);
        using var signIn = await SendAsync(HttpMethod.Post, "/api/v2/login", null, form);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var session = SigninFixture.SetCookies(signIn).Single(c => c.StartsWith(sessionName + "=", StringComparison.Ordinal));
        Assert.Equal(sessionName.StartsWith("__Host-", StringComparison.Ordinal), session.Contains("secure", StringComparison.OrdinalIgnoreCase));
        var (compatName, compat) = SigninFixture.FindCookie(signIn, CompatKeys.CookiePrefix)!.Value;
        var ticket = session.Split(';')[0][(sessionName.Length + 1)..];

        // As issued now, and as the version before issued them.
        foreach (var (sessionValue, compatValue) in new[] { (ticket, compat), (BeforeTheUpdate(factory, ticket), await BeforeTheUpdateAsync(factory, compat)) })
        {
            var both = $"{sessionName}={sessionValue}; {compatName}={compatValue}";
            for (var visit = 0; visit < 2; visit++)
            {
                using var page = await SendAsync(HttpMethod.Get, "/api/v2/token/me", both);
                Assert.True(await SignedInAsync(page));
                Assert.Empty(SigninFixture.SetCookies(page));
            }

            using var sessionOnly = await SendAsync(HttpMethod.Get, "/api/v2/token/me", $"{sessionName}={sessionValue}");
            Assert.True(await SignedInAsync(sessionOnly));
            using var compatOnly = await SendAsync(HttpMethod.Get, "/api/v2/token/me", $"{compatName}={compatValue}");
            Assert.Equal(cookieDomain is null, await SignedInAsync(compatOnly));
            using var nginx = await SendAsync(HttpMethod.Get, "/auth/check?group=998", $"{compatName}={compatValue}");
            Assert.Equal(HttpStatusCode.OK, nginx.StatusCode);
            using var gate = await SendAsync(HttpMethod.Get, "/api/v2/auth/998", $"{compatName}={compatValue}");
            Assert.Equal(HttpStatusCode.OK, gate.StatusCode);
        }

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? cookie, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "203.0.113.50");
            if (untrustedProxy)
            {
                request.Headers.Add("X-Forwarded-Proto", "https");
                request.Headers.Add("X-Forwarded-For", "198.51.100.7");
            }

            if (cookie is not null)
            {
                request.Headers.Add("Cookie", cookie);
            }

            return await client.SendAsync(request, Ct);
        }
    }

    private static async Task<bool> SignedInAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return json.RootElement.GetProperty("response").GetProperty("data").GetProperty("loggedin").GetBoolean();
    }

    // The same session, marked only as host-only.
    private static string BeforeTheUpdate(HomePortFactory factory, string value)
    {
        var format = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(AuthSetup.Scheme).TicketDataFormat;
        var ticket = format.Unprotect(value)!;
        ticket.Properties.Items[SessionCookie.HostOnlyMarker] = "1";
        return format.Protect(ticket);
    }

    // The same token, without the host it was issued for.
    private static async Task<string> BeforeTheUpdateAsync(HomePortFactory factory, string token)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var key = await scope.ServiceProvider.GetRequiredService<CompatKeys>().GetSigningKeyAsync(Ct);
        var claims = CompatToken.Read(token, key, DateTimeOffset.UtcNow)!;
        return CompatToken.Create(new CompatTokenClaims(claims.UserId, claims.Name, claims.Email, claims.Image, claims.Group, claims.GroupId, claims.SessionId, claims.IssuedAt, claims.Expires), key);
    }
}
