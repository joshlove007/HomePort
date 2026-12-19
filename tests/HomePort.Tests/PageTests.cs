using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;

namespace HomePort.Tests;

public sealed partial class PageTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public PageTests(HomePortFactory factory) => _factory = factory;

    [Fact]
    public async Task Healthz_returns_ok()
    {
        using var client = _factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Home_page_is_static_html_with_the_product_name_and_security_headers()
    {
        // Signed in: with no tabs for guests, a guest would be sent to the sign-in page instead.
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("home-viewer", GroupLevels.User));

        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<h1>HomePort</h1>", html, StringComparison.Ordinal);
        Assert.Contains("Every SHIP has a HomePort.", html, StringComparison.Ordinal);
        Assert.Contains("homeport-logo", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<!--Blazor:{", html, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'self'", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public async Task The_blazor_script_the_home_page_references_downloads()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("script-viewer", GroupLevels.User));
        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        var script = BlazorScript().Match(html);
        Assert.True(script.Success, "The home page doesn't reference blazor.web.js");
        using var response = await client.GetAsync(new Uri("/" + script.Value, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Sign_in_page_shows_the_password_form()
    {
        using var client = _factory.AnonymousClient();

        var html = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Contains("name=\"Password\"", html, StringComparison.Ordinal);
        Assert.Contains("__RequestVerificationToken", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_sends_anonymous_visitors_to_sign_in()
    {
        using var client = _factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri("/admin", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/signin?rd=%2Fadmin", response.Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task Admin_is_forbidden_for_a_user_and_open_to_a_co_admin()
    {
        using var userClient = await _factory.SignedInClientAsync(await _factory.AddUserAsync("plain-user", GroupLevels.User));
        using var coAdminClient = await _factory.SignedInClientAsync(await _factory.AddUserAsync("co-admin", GroupLevels.CoAdmin));

        using var denied = await userClient.GetAsync(new Uri("/admin", UriKind.Relative), TestContext.Current.CancellationToken);
        using var allowed = await coAdminClient.GetAsync(new Uri("/admin", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("No access", await denied.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var html = await allowed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("mud-layout", html, StringComparison.Ordinal);
        Assert.Contains("<!--Blazor:{", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_pages_show_the_not_found_page()
    {
        using var client = _factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri("/no-such-page", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Nothing here", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Unknown_compat_routes_answer_with_the_organizr_envelope(string method)
    {
        using var client = _factory.AnonymousClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), new Uri("/api/v2/no-such-route/x.y", UriKind.Relative)), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json; charset=UTF-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(
            $$$$"""{"response":{"result":"error","message":"Endpoint Not Found or Defined","data":{"endpoint":"/api/v2/no-such-route/x.y","method":"{{{{method}}}}"}}}""",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Other_api_paths_get_bare_status_codes_not_pages()
    {
        using var client = _factory.AnonymousClient();

        using var response = await client.GetAsync(new Uri("/api/no-such-route", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pages_link_a_web_app_manifest_whose_icons_download()
    {
        using var client = _factory.AnonymousClient();
        var ct = TestContext.Current.CancellationToken;
        var html = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), ct);

        var link = ManifestLink().Match(html);
        Assert.True(link.Success, "The page doesn't link a manifest");
        Assert.Contains("<link rel=\"apple-touch-icon\" href=\"pwa/apple-touch-icon.png\"", html, StringComparison.Ordinal);
        using var response = await client.GetAsync(new Uri("/" + link.Groups[1].Value, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/manifest+json", response.Content.Headers.ContentType?.MediaType);

        using var manifest = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("HomePort", manifest.RootElement.GetProperty("name").GetString());
        Assert.Equal("standalone", manifest.RootElement.GetProperty("display").GetString());
        var icons = manifest.RootElement.GetProperty("icons").EnumerateArray().ToList();
        Assert.Contains(icons, icon => icon.GetProperty("purpose").GetString() == "maskable");
        foreach (var src in icons.Select(icon => icon.GetProperty("src").GetString()).Append("/pwa/apple-touch-icon.png"))
        {
            using var image = await client.GetAsync(new Uri(src!, UriKind.Relative), ct);
            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        }
    }

    [GeneratedRegex(@"<link rel=""manifest"" href=""([^""]+)""")]
    private static partial Regex ManifestLink();

    [GeneratedRegex(@"_framework/blazor\.web[^""]*\.js")]
    private static partial Regex BlazorScript();
}
