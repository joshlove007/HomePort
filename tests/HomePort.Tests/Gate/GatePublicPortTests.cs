using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Sso.Jellyfin;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>HomePort's public address on another port than 443: its apps are there too, and nobody else's port counts.</summary>
public sealed class GatePublicPortTests : IAsyncLifetime
{
    private const string App = "app.example.com";
    private const string Origin = "https://app.example.com:8443";
    private const string Portal = "https://portal.example.com:8443";

    private GateBackend _backend = null!;
    private HomePortFactory _factory = null!;
    private HttpClient _client = null!;
    private int _id;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _backend = await GateBackend.StartAsync();
        _factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Portal)] };
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        await _factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.ProxyEnabled = true;
            await settings.SaveAsync(GateSettings.Section, gate);
            var app = new GatedApp { Host = App, BackendUrl = _backend.Url, AllowLocalBackend = true, Mode = GateMode.Gate, MinGroupId = GroupLevels.User, HostOnlyCookie = true };
            db.GatedApps.Add(app);
            await db.SaveChangesAsync();
            _id = app.Id;
        });
        await _factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await _backend.DisposeAsync();
    }

    [Theory]
    [InlineData("app.example.com:8443", "portal.example.com:8443")]
    // A proxy that leaves the port out of Host, and ones a stranger made up.
    [InlineData("app.example.com", "portal.example.com")]
    [InlineData("app.example.com:9999", "portal.example.com:9999")]
    public async Task The_sign_in_goes_there_and_back(string appHost, string portalHost)
    {
        var (session, _) = await SessionAsync();

        using var start = await SendAsync(appHost, "/calendar?week=2");
        Assert.Equal($"{Portal}{GateHandshake.PortalPath}", start.Headers.Location!.GetLeftPart(UriPartial.Path));
        var state = Cookie(start, GateHandshake.StateCookie);
        var query = QueryHelpers.ParseQuery(start.Headers.Location.Query).ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString());
        query["rd"] = "https://app.example.com:9999/calendar?week=2";
        using var issued = await SendAsync(portalHost, QueryHelpers.AddQueryString(GateHandshake.PortalPath, query), session, ("X-Forwarded-Host", "app.example.com:9999"), ("X-Forwarded-Port", "9999"));
        Assert.Equal($"{Origin}{GateMiddleware.HandshakePath}", issued.Headers.Location!.GetLeftPart(UriPartial.Path));

        using var redeemed = await SendAsync(appHost, issued.Headers.Location.PathAndQuery, state);
        Assert.Equal("/calendar?week=2", redeemed.Headers.Location?.OriginalString);
        using var inside = await SendAsync(appHost, "/calendar?week=2", Cookie(redeemed, GateHandshake.HostCookie));
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
    }

    [Fact]
    public async Task The_card_of_a_sign_in_loop_leads_back_there()
    {
        var (session, id) = await SessionAsync();
        for (var i = 0; i < 20; i++)
        {
            _factory.Services.GetRequiredService<GateSignInLoops>().Note(_id, id);
        }

        using var page = await SendAsync("portal.example.com", $"/signin?{GateHandshake.LoopParameter}={_id}", session);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains($"href=\"{Origin}/\"", await page.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://jellyfin.example.com:8443/", Portal, "jellyfin.example.com")]
    [InlineData("https://jellyfin.example.com/", Portal, null)]
    [InlineData("https://jellyfin.example.com/", "https://portal.example.com", "jellyfin.example.com")]
    [InlineData("https://jellyfin.example.com:8443/", "https://portal.example.com", null)]
    [InlineData("https://jellyfin.example.com/", null, "jellyfin.example.com")]
    public void Jellyfins_hand_off_is_for_an_address_the_gate_serves(string browserUrl, string? publicUrl, string? host) =>
        Assert.Equal(host, JellyfinHandoff.HostOf(browserUrl, publicUrl));

    private async Task<(string Cookie, string Id)> SessionAsync()
    {
        var user = await _factory.AddUserAsync("port-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        using var response = await _client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var value = Assert.Single(SigninFixture.SetCookies(response), cookie => cookie.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)).Split(';')[0].Split('=', 2)[1];
        return ($"{SessionCookie.SecureName}={value}", await _factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Cancel)));
    }

    private static string Cookie(HttpResponseMessage response, string name) =>
        Assert.Single(SigninFixture.SetCookies(response), cookie => cookie.StartsWith($"{GateHandshake.SecurePrefix}{name}=", StringComparison.Ordinal) && !cookie.Contains("1970", StringComparison.Ordinal)).Split(';')[0];

    private async Task<HttpResponseMessage> SendAsync(string host, string path, string? cookie = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7");
        request.Headers.Add("X-Forwarded-Proto", "https");
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await _client.SendAsync(request, Cancel);
    }
}
