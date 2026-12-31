using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>Names such as <c>bücher.example.com</c>, which browsers send as <c>xn--bcher-kva</c> and .NET hands over readable.</summary>
public sealed class InternationalHostTests : IAsyncLifetime
{
    private const string Portal = "xn--hmepage-90a.example.com";
    private const string App = "xn--bcher-kva.example.com";
    private const string Closed = "xn--gschlossen-x7a.example.com";

    private const string Other = "xn--mnchen-3ya.example.com";

    private readonly HomePortFactory _factory = new()
    {
        Settings = [("HomePort:PublicUrl", "https://" + Portal), ("HomePort:TrustedProxyNetworks:0", "10.250.80.1/32")],
    };

    private GateBackend _backend = null!;
    private Uri _http = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _backend = await GateBackend.StartAsync();
        _factory.UseKestrel(0);
        _factory.StartServer();
        _http = _factory.ClientOptions.BaseAddress;
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true, LanNetworks = [] }, Ct);
            GatedApp Made(string host, GateMode mode) => new() { Host = host, BackendUrl = _backend.Url, AllowLocalBackend = true, Mode = mode, MinGroupId = GroupLevels.User };
            // The first one isn't the right way to write any name. It must not take the others down.
            db.GatedApps.AddRange(Made("xn--a.example.com", GateMode.Open), Made(App, GateMode.Open), Made(Closed, GateMode.Gate), Made("plain.example.com", GateMode.Open));
            await db.SaveChangesAsync(Ct);
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _backend.DisposeAsync();
    }

    [Fact]
    public async Task The_gate_and_the_portal_know_their_names()
    {
        foreach (var app in new[] { App, App.ToUpperInvariant(), App + ".", App + ":8443", "plain.example.com" })
        {
            using var answer = await SendAsync(app, "/some/page");
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Contains("/some/page", await answer.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using var portal = await SendAsync(Portal, "/signin");
        Assert.Equal(HttpStatusCode.OK, portal.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_app_that_asks_for_a_sign_in_still_does_and_lets_people_in_after_it(bool proxySaysHttps)
    {
        using (var api = await SendAsync(Closed, "/secret", proxySaysHttps, accept: "application/json"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
        }

        using var page = await SendAsync(Closed, "/secret", proxySaysHttps);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        var ask = page.Headers.Location!;
        Assert.Equal(Portal, ask.Host);

        // Not signed in: HomePort's own sign-in page, not the app.
        using (var nobody = await SendAsync(Portal, ask.PathAndQuery, proxySaysHttps))
        {
            Assert.Contains("/signin", nobody.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        var user = await _factory.AddUserAsync("reader", GroupLevels.User);
        using var signedIn = await SendAsync(Portal, $"/test/signin?user={user.Id}", proxySaysHttps);
        var session = Cookies(signedIn);
        Assert.Contains("__Host-", session, StringComparison.Ordinal);
        using var back = await SendAsync(Portal, ask.PathAndQuery, proxySaysHttps, session);
        Assert.Equal(Closed, back.Headers.Location!.Host);
        using var arrived = await SendAsync(Closed, back.Headers.Location.PathAndQuery, proxySaysHttps, Cookies(page));
        using var secret = await SendAsync(Closed, "/secret", proxySaysHttps, Cookies(arrived));
        Assert.Equal(HttpStatusCode.OK, secret.StatusCode);

        // One app's cookie is nothing to HomePort's own pages.
        using var account = await SendAsync(Portal, "/account", proxySaysHttps, Cookies(arrived));
        Assert.Equal(HttpStatusCode.Redirect, account.StatusCode);
    }

    [Theory]
    [InlineData(Other)]
    [InlineData("xn--a.example.com")]
    [InlineData("xn--.example.com")]
    [InlineData("xn--99999999999.example.com")]
    // plain.example.com in wide letters, and bücher with a capital, which nothing writes that way.
    [InlineData("xn--mi7cqahkg.example.com")]
    [InlineData("xn--Bcher-2pa.example.com")]
    [InlineData("xn--plain-.example.com")]
    public async Task Another_or_a_broken_name_is_unknown(string host)
    {
        try
        {
            using var answer = await SendAsync(host, "/signin");
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.False(answer.Headers.Contains("Set-Cookie"));
        }
        catch (HttpRequestException e) when (e.InnerException is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } && host != Other)
        {
            // ASP.NET itself closes the connection when it can't read a name, before HomePort sees the request.
        }
    }

    [Fact]
    public async Task Signing_in_returns_to_this_host_and_its_apps_only()
    {
        foreach (var (url, to) in new[]
        {
            ($"https://{Portal}/account", "/account"), ("https://hömepage.example.com/account", "/account"),
            ("https://xn--mnchen-3ya.example.com/", "/"), ($"https://{Portal}.example.net/account", "/"),
        })
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            (http.Request.Scheme, http.Request.Host) = ("https", HostString.FromUriComponent(Portal));
            Assert.Equal(to, await ReturnUrls.ResolveAsync(http, url, new SigninSettings(), Ct));
        }
    }

    [Theory]
    [InlineData("bücher.example.com", "xn--bcher-kva.example.com")]
    [InlineData("BÜCHER.example.com", "xn--bcher-kva.example.com")]
    [InlineData("Example.com.", "Example.com.")]
    [InlineData("[::1]", "[::1]")]
    [InlineData("ｅxample.com", "ｅxample.com")]
    [InlineData("example。com", "example。com")]
    [InlineData("exa\u00admple.com", "exa\u00admple.com")]
    [InlineData("xn--ü.example", "xn--ü.example")]
    [InlineData("-bücher.example", "-bücher.example")]
    [InlineData(null, "")]
    public void Only_a_name_that_reads_the_same_is_the_same(string? name, string ascii) => Assert.Equal(ascii, HostNames.Ascii(name));

    [Fact]
    public void The_port_stays()
    {
        var request = new DefaultHttpContext().Request;
        request.Host = HostString.FromUriComponent(App + ":8443");
        Assert.Equal((App, App + ":8443"), (request.HostName(), request.Authority()));
        request.Host = new HostString("[::1]", 8080);
        Assert.Equal(("[::1]", "[::1]:8080"), (request.HostName(), request.Authority()));
    }

    private static string Cookies(HttpResponseMessage response) =>
        string.Join("; ", (response.Headers.TryGetValues("Set-Cookie", out var set) ? set : []).Select(cookie => cookie.Split(';')[0]).Where(cookie => !cookie.EndsWith('=')));

    // As a proxy with https in front of it sends them. Some don't say that it was https.
    private async Task<HttpResponseMessage> SendAsync(string host, string path, bool saysHttps = true, string? cookies = null, string accept = "text/html")
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_http, path));
        request.Headers.Host = host;
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "10.250.80.1");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        request.Headers.Add("Accept", accept);
        if (saysHttps)
        {
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        if (!string.IsNullOrEmpty(cookies))
        {
            request.Headers.Add("Cookie", cookies);
        }

        return await client.SendAsync(request, Ct);
    }
}
