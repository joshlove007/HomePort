using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>The framing rewrite, the http redirect fix and the Set-Cookie filter on their own (docs/gate.md).</summary>
public sealed class GateFramingRewriteTests
{
    private const string P = "https://portal.example.com";

    [Theory]
    // No framing headers: "Allow" leaves them alone, "Only" adds 'self' and HomePort.
    [InlineData(GateFraming.AllowHomePort, null, null, null)]
    [InlineData(GateFraming.OnlyHomePort, null, null, $"frame-ancestors 'self' {P}")]
    [InlineData(GateFraming.AllowHomePort, "DENY", null, $"frame-ancestors {P}")]
    [InlineData(GateFraming.AllowHomePort, "sameorigin", null, $"frame-ancestors 'self' {P}")]
    // Several or unknown X-Frame-Options values count as DENY.
    [InlineData(GateFraming.AllowHomePort, "SAMEORIGIN, DENY", null, $"frame-ancestors {P}")]
    [InlineData(GateFraming.AllowHomePort, "ALLOW-FROM https://x.example", null, $"frame-ancestors {P}")]
    [InlineData(GateFraming.AllowHomePort, "DENY", "default-src 'self'; frame-ancestors 'none'", $"default-src 'self'; frame-ancestors {P}")]
    [InlineData(GateFraming.AllowHomePort, null, "frame-ancestors 'self' chrome-extension://a", $"frame-ancestors 'self' {P} chrome-extension://a")]
    [InlineData(GateFraming.AllowHomePort, null, "frame-ancestors *", "frame-ancestors *")]
    // An enforced frame-ancestors makes browsers ignore X-Frame-Options, so it decides alone.
    [InlineData(GateFraming.AllowHomePort, "DENY", "frame-ancestors *", "frame-ancestors *")]
    [InlineData(GateFraming.AllowHomePort, "DENY", "frame-ancestors 'self'", $"frame-ancestors 'self' {P}")]
    [InlineData(GateFraming.OnlyHomePort, "SAMEORIGIN", "frame-ancestors https://a.example", $"frame-ancestors {P} https://a.example")]
    [InlineData(GateFraming.OnlyHomePort, null, "frame-ancestors *", $"frame-ancestors 'self' {P}")]
    [InlineData(GateFraming.AllowHomePort, null, "frame-ancestors https: 'none'", $"frame-ancestors {P}")]
    // Only frame-ancestors changes: the nonce and every other directive stay as they were.
    [InlineData(GateFraming.AllowHomePort, null, "default-src 'self'; script-src 'nonce-r4nd0m' 'strict-dynamic'; frame-ancestors 'none'; img-src data:",
        $"default-src 'self'; script-src 'nonce-r4nd0m' 'strict-dynamic'; img-src data:; frame-ancestors {P}")]
    // Comma-separated policies in one field: the new directive goes to the first; sources must be in every policy.
    [InlineData(GateFraming.AllowHomePort, null, "default-src 'self'; frame-ancestors 'self' https://a.example, frame-ancestors https://a.example https://b.example",
        $"default-src 'self'; frame-ancestors {P} https://a.example")]
    [InlineData(GateFraming.AppDecides, "DENY", "frame-ancestors 'none'", "frame-ancestors 'none'")]
    // The app's word stands whatever it is; only an answer that says nothing a browser listens to gets HomePort's.
    [InlineData(GateFraming.AppOrHomePort, null, null, $"frame-ancestors 'self' {P}")]
    [InlineData(GateFraming.AppOrHomePort, null, "default-src 'self'", $"default-src 'self'; frame-ancestors 'self' {P}")]
    [InlineData(GateFraming.AppOrHomePort, "DENY", null, null)]
    [InlineData(GateFraming.AppOrHomePort, "sameorigin", "default-src 'self'", "default-src 'self'")]
    [InlineData(GateFraming.AppOrHomePort, "ALLOW-FROM https://x.example", null, $"frame-ancestors {P}")]
    [InlineData(GateFraming.AppOrHomePort, null, "frame-ancestors 'none'", "frame-ancestors 'none'")]
    [InlineData(GateFraming.AppOrHomePort, null, "default-src 'self', frame-ancestors https://a.example", "default-src 'self', frame-ancestors https://a.example")]
    [InlineData(GateFraming.AppOrHomePort, null, "frame-ancestors *", "frame-ancestors *")]
    public void Framing_headers_are_rewritten_as_the_table_says(GateFraming framing, string? xfo, string? csp, string? expected)
    {
        var headers = Headers(xfo, csp);

        GateFramingRewrite.Apply(headers, framing, P, []);

        Assert.Equal(expected, headers.ContentSecurityPolicy.Count == 0 ? null : headers.ContentSecurityPolicy.ToString());
        Assert.Equal(xfo, headers.XFrameOptions.Count == 0 ? null : headers.XFrameOptions.ToString());
    }

    [Fact]
    public void Two_policy_fields_each_lose_frame_ancestors_and_only_the_first_gets_the_new_one()
    {
        var headers = Headers(null, null);
        headers.ContentSecurityPolicy = new([
            "default-src 'self'; frame-ancestors 'self' https://a.example",
            "frame-ancestors 'self' https://a.example https://b.example; img-src *",
        ]);

        Assert.Equal(FramingOutcome.Rewritten, GateFramingRewrite.Apply(headers, GateFraming.AllowHomePort, P, ["https://dash.example.com"]));

        Assert.Equal([$"default-src 'self'; frame-ancestors 'self' {P} https://dash.example.com https://a.example", "img-src *"], headers.ContentSecurityPolicy.ToArray());
    }

    [Theory]
    [InlineData("default-src 'self'; fr@me-ancestors 'none'")]
    [InlineData("default-src 'self'; frame-ancestors 'none'\u0001")]
    [InlineData("default-src 'self'; frame_ancestors 'none'")]
    public void An_unreadable_policy_is_left_as_it_is(string csp)
    {
        var headers = Headers("DENY", csp);

        Assert.Equal(FramingOutcome.Unreadable, GateFramingRewrite.Apply(headers, GateFraming.AllowHomePort, P, []));

        Assert.Equal(csp, headers.ContentSecurityPolicy.ToString());
        Assert.Equal("DENY", headers.XFrameOptions.ToString());
    }

    [Theory]
    [InlineData(null, $"frame-ancestors 'self' {P} https://dash.example.com")]
    [InlineData("SAMEORIGIN", $"frame-ancestors 'self' {P} https://dash.example.com")]
    [InlineData("DENY", $"frame-ancestors {P} https://dash.example.com")]
    public void Only_homeport_keeps_an_unreadable_policy_and_adds_one_that_only_tightens(string? xfo, string added)
    {
        const string Unreadable = "default-src 'self'; bad@directive x";
        var headers = Headers(xfo, Unreadable);

        Assert.Equal(FramingOutcome.Unreadable, GateFramingRewrite.Apply(headers, GateFraming.OnlyHomePort, P, ["https://dash.example.com"]));

        Assert.Equal([Unreadable, added], headers.ContentSecurityPolicy.ToArray());
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("DENY", 1)]
    public void An_app_that_decides_with_a_policy_the_gate_cannot_read_is_never_left_open(string? xfo, int policies)
    {
        var headers = Headers(xfo, "default-src 'self'; bad@directive x");

        GateFramingRewrite.Apply(headers, GateFraming.AppOrHomePort, P, []);

        Assert.Equal(policies, headers.ContentSecurityPolicy.Count);
    }

    [Fact]
    public void Allowing_an_app_that_lets_everyone_frame_it_still_cleans_its_report_only_policy()
    {
        var headers = Headers(null, null);
        headers[GateFramingRewrite.ReportOnlyHeader] = "default-src 'none'; frame-ancestors 'none'";

        GateFramingRewrite.Apply(headers, GateFraming.AllowHomePort, P, []);

        Assert.False(headers.ContainsKey("Content-Security-Policy"));
        Assert.Equal("default-src 'none'", headers[GateFramingRewrite.ReportOnlyHeader].ToString());
    }

    [Theory]
    [InlineData("https://[2001:db8::1]/", "https://[2001:db8::1]")]
    [InlineData("https://[2001:DB8::1]:8443/homeport", "https://[2001:db8::1]:8443")]
    [InlineData("HTTPS://Portal.Example.com:443/", "https://portal.example.com")]
    [InlineData("http://bücher.example:8080/", "http://xn--bcher-kva.example:8080")]
    [InlineData("ftp://portal.example.com/", null)]
    public void Homeports_origin_keeps_ipv6_brackets_punycode_and_a_non_default_port(string url, string? expected) =>
        Assert.Equal(expected, GateFramingRewrite.Origin(new Uri(url)));

    [Theory]
    [InlineData(GateFraming.AppDecides, GateFraming.AppDecides)]
    [InlineData((GateFraming)9, GateFraming.OnlyHomePort)]
    public void An_unknown_choice_about_frames_is_the_strict_one(GateFraming stored, GateFraming used)
    {
        var app = new GatedApp { Host = "grafana.example.com", BackendUrl = "http://192.168.1.10:3000/", Framing = stored };
        Assert.Equal(used, GateConfig.ToRoute(app, [], P, [], 1)!.Framing);
    }

    [Fact]
    public void Routes_never_depend_on_a_usable_homeport_origin_and_health_checks_send_the_live_host()
    {
        var preserved = GateConfig.ToRoute(new GatedApp { Host = "grafana.example.com", BackendUrl = "http://192.168.1.10:3000/", Framing = GateFraming.OnlyHomePort }, [], null, [], 1);
        var backendHost = GateConfig.ToRoute(new GatedApp { Host = "kuma.example.com", BackendUrl = "http://192.168.1.11:3001/", PreserveHost = false }, [], P, [], 1);

        Assert.NotNull(preserved);
        Assert.Null(preserved.PortalOrigin);
        using var live = GateHealth.Request(preserved);
        using var own = GateHealth.Request(backendHost!);
        Assert.Equal("grafana.example.com", live.Headers.Host);
        Assert.Null(own.Headers.Host);
    }

    [Fact]
    public void Answers_merged_over_a_stored_page_never_get_a_policy_they_didnt_carry()
    {
        var bare = Headers("DENY", null);
        var carried = Headers("DENY", "default-src 'self'; frame-ancestors 'none'");

        Assert.Equal(FramingOutcome.Unchanged, GateFramingRewrite.Apply(bare, GateFraming.OnlyHomePort, P, [], mayAddPolicy: false));
        Assert.Equal(FramingOutcome.Rewritten, GateFramingRewrite.Apply(carried, GateFraming.OnlyHomePort, P, [], mayAddPolicy: false));

        Assert.False(bare.ContainsKey("Content-Security-Policy"));
        Assert.Equal($"default-src 'self'; frame-ancestors {P}", carried.ContentSecurityPolicy.ToString());
    }

    [Fact]
    public void Report_only_policies_lose_frame_ancestors_so_allowed_framing_isnt_reported()
    {
        var mixed = Headers("DENY", null);
        mixed[GateFramingRewrite.ReportOnlyHeader] = "default-src 'none'; frame-ancestors 'none'";
        var alone = Headers("DENY", null);
        alone[GateFramingRewrite.ReportOnlyHeader] = "frame-ancestors 'none'";

        GateFramingRewrite.Apply(mixed, GateFraming.AllowHomePort, P, []);
        GateFramingRewrite.Apply(alone, GateFraming.AllowHomePort, P, []);

        Assert.Equal("default-src 'none'", mixed[GateFramingRewrite.ReportOnlyHeader].ToString());
        Assert.False(alone.ContainsKey(GateFramingRewrite.ReportOnlyHeader));
    }

    [Theory]
    [InlineData("https://dash.example.com", "https://dash.example.com")]
    [InlineData(" HTTPS://Dash.Example.com/ ", "https://dash.example.com")]
    [InlineData("http://192.168.1.5:8123", "http://192.168.1.5:8123")]
    [InlineData("https://dash.example.com/path", null)]
    [InlineData("https://user@dash.example.com", null)]
    [InlineData("https://dash.example.com/?x=1", null)]
    [InlineData("ftp://dash.example.com", null)]
    [InlineData("chrome-extension://abc", null)]
    [InlineData("*", null)]
    [InlineData("'self'", null)]
    [InlineData("https://*.example.com", null)]
    [InlineData("https://a.example.com;script-src", null)]
    public void Extra_origins_must_be_bare_http_origins(string value, string? expected) =>
        Assert.Equal(expected, GateFramingRewrite.NormalizeOrigin(value));

    [Fact]
    public void Extra_origins_from_the_admin_page_are_checked_and_kept_once()
    {
        var (origins, invalid) = GateAdmin.ParseFrameAncestors("https://a.example, https://A.example/\nhttps://b.example");
        Assert.Equal(["https://a.example", "https://b.example"], origins);
        Assert.Null(invalid);
        Assert.Equal("https://a.example/x", GateAdmin.ParseFrameAncestors("https://b.example https://a.example/x").Invalid);
        Assert.NotNull(GateAdmin.ParseFrameAncestors(string.Join(' ', Enumerable.Range(1, GateAdmin.MaxFrameAncestors + 1).Select(i => $"https://a{i}.example"))).Invalid);

        // The limit counts sites, not how often they were typed.
        var full = Enumerable.Range(1, GateAdmin.MaxFrameAncestors).Select(i => $"https://a{i}.example").ToList();
        var repeated = GateAdmin.ParseFrameAncestors(string.Join(' ', full.Append("HTTPS://A1.example/").Append(full[^1])));
        Assert.Null(repeated.Invalid);
        Assert.Equal(full, repeated.Origins);
    }

    [Theory]
    [InlineData("http://sonarr.example.com/login?rd=%2F#x", "https://sonarr.example.com/login?rd=%2F#x")]
    [InlineData("HTTP://SONARR.example.com:80/", "https://sonarr.example.com/")]
    [InlineData("http://sonarr.example.com", "https://sonarr.example.com/")]
    [InlineData("http://sonarr.example.com?x", "https://sonarr.example.com?x")]
    [InlineData("http://sonarr.example.com:8989/", null)]
    [InlineData("http://other.example.com/", null)]
    [InlineData("http://sonarr.example.com.evil.example/", null)]
    [InlineData("http://evil@sonarr.example.com/", null)]
    [InlineData("/login", null)]
    [InlineData("https://sonarr.example.com/", null)]
    public void Http_redirects_to_the_apps_own_host_become_https(string location, string? expected)
    {
        IHeaderDictionary headers = new HeaderDictionary { ["Location"] = location };

        Assert.Equal(expected is not null, GateFramingRewrite.FixHttpRedirect(headers, "sonarr.example.com", "https://sonarr.example.com"));
        Assert.Equal(expected ?? location, headers.Location.ToString());
    }

    [Theory]
    [InlineData("http://sonarr.example.com/login?x", "https://sonarr.example.com:8443/login?x")]
    [InlineData("http://sonarr.example.com:80", "https://sonarr.example.com:8443/")]
    [InlineData("http://sonarr.example.com:8443/", "https://sonarr.example.com:8443/")]
    [InlineData("http://sonarr.example.com:8989/", null)]
    [InlineData("http://sonarr.example.com:84430/", null)]
    [InlineData("http://sonarr.example.com:9999@evil.example/", null)]
    public void They_get_the_port_of_homeports_public_address(string location, string? expected)
    {
        IHeaderDictionary headers = new HeaderDictionary { ["Location"] = location };

        Assert.Equal(expected is not null, GateFramingRewrite.FixHttpRedirect(headers, "sonarr.example.com", "https://sonarr.example.com:8443"));
        Assert.Equal(expected ?? location, headers.Location.ToString());
    }

    [Fact]
    public void Set_cookie_fields_for_homeport_credentials_are_dropped_whatever_their_case()
    {
        IHeaderDictionary headers = new HeaderDictionary
        {
            ["Set-Cookie"] = new([
                "homeport_session=evil; Domain=.example.com; Path=/; HttpOnly",
                "HOMEPORT_SESSIONC1=a",
                "homeport_sessionc2=b",
                " homeport_session =c",
                "=homeport_session=d",
                "__Host-homeport_gate=e; Path=/; Secure",
                "homeport_gate_state=f",
                ".AspNetCore.Antiforgery.abc=g",
                "Organizr_Token_1234=h; Domain=.example.com",
                "connect.sid=s; HttpOnly",
                "SonarrAuth=t; Secure; SameSite=Lax",
                "homeport_theme=dark",
                "homeport_sessionx=1",
                "app_sessionC1=2",
            ]),
        };

        var dropped = GateTransforms.DropCredentialSetCookies(headers, ".AspNetCore.Antiforgery.abc");

        Assert.Equal(["session", "session", "session", "session", "session", "gate", "gate", "antiforgery", "organizr"], dropped);
        Assert.Equal(["connect.sid=s; HttpOnly", "SonarrAuth=t; Secure; SameSite=Lax", "homeport_theme=dark", "homeport_sessionx=1", "app_sessionC1=2"], headers.SetCookie.ToArray());
    }

    [Theory]
    [InlineData(null, null, "https", true)]
    [InlineData("SAMEORIGIN", null, "https", false)]
    [InlineData("DENY", $"frame-ancestors {P}", "https", true)]
    [InlineData(null, "frame-ancestors 'self'", "https", false)]
    [InlineData(null, "frame-ancestors https://*.example.com", "https", true)]
    [InlineData(null, "frame-ancestors https:", "https", true)]
    [InlineData(null, "frame-ancestors https://portal.example.com:8443", "https", false)]
    [InlineData(null, "frame-ancestors *, frame-ancestors 'none'", "https", false)]
    [InlineData(null, "fr@me-ancestors *", "https", null)]
    // A wildcard host matches any host of that scheme.
    [InlineData(null, "frame-ancestors https://*", "https", true)]
    [InlineData(null, "frame-ancestors https://*:*", "https", true)]
    [InlineData(null, "frame-ancestors wss://*", "https", false)]
    // A source without a scheme takes the gated page's: an https page's doesn't cover http, an http page's covers both.
    [InlineData(null, "frame-ancestors portal.example.com", "https", true)]
    [InlineData(null, "frame-ancestors portal.example.com", "http", true)]
    [InlineData(null, "frame-ancestors *.example.com", "https", true)]
    [InlineData(null, "frame-ancestors portal.example.com", "wss", false)]
    public void The_frame_hint_reads_whether_homeport_may_frame_the_answer(string? xfo, string? csp, string pageScheme, bool? allowed) =>
        Assert.Equal(allowed, GateFramingRewrite.Allows(Headers(xfo, csp), P, pageScheme));

    [Fact]
    public void A_scheme_less_source_on_an_https_page_doesnt_match_an_http_portal() =>
        Assert.False(GateFramingRewrite.Allows(Headers(null, "frame-ancestors portal.example.com"), "http://portal.example.com", "https"));

    [Theory]
    [InlineData("SAMEORIGIN", null, true)]
    [InlineData(null, "frame-ancestors 'self'", true)]
    [InlineData("DENY", "frame-ancestors 'self'", true)]
    public void A_path_mode_apps_self_policy_allows_its_own_portal_origin(string? xfo, string? csp, bool allowed) =>
        Assert.Equal(allowed, GateFramingRewrite.Allows(Headers(xfo, csp), P, "https", P));

    [Fact]
    public void The_admin_page_describes_what_the_app_sends_and_what_the_gate_would_send()
    {
        var sameOrigin = new GateFramingHeaders(["SAMEORIGIN"], []);
        var vaultwarden = new GateFramingHeaders(["SAMEORIGIN"], ["default-src 'self'; frame-ancestors 'self' chrome-extension://a"]);
        var unreadable = new GateFramingHeaders(["DENY"], ["fr@me-ancestors 'none'"]);

        Assert.Equal("Sends X-Frame-Options: SAMEORIGIN", GateFramingRewrite.Describe(sameOrigin));
        Assert.Equal("Sends X-Frame-Options: SAMEORIGIN and Content-Security-Policy frame-ancestors 'self' chrome-extension://a", GateFramingRewrite.Describe(vaultwarden));
        Assert.Equal("Sends no framing headers: any site may show it.", GateFramingRewrite.Describe(new GateFramingHeaders([], [])));
        // An unreadable policy: the description doesn't guess what browsers make of it.
        Assert.Equal("Sends a Content-Security-Policy HomePort can't read, so the gate keeps it exactly as it is.", GateFramingRewrite.Describe(unreadable));
        Assert.Equal(new FramingPreview($"frame-ancestors 'self' {P}", false), GateFramingRewrite.Preview(sameOrigin, GateFraming.AllowHomePort, P, []));
        Assert.Equal(new FramingPreview($"frame-ancestors 'self' {P} chrome-extension://a", false), GateFramingRewrite.Preview(vaultwarden, GateFraming.OnlyHomePort, P, []));
        Assert.Null(GateFramingRewrite.Preview(new GateFramingHeaders([], []), GateFraming.AllowHomePort, P, []));
        // "Only HomePort" adds a policy of its own next to the unreadable one; "Allow" changes nothing.
        Assert.Equal(new FramingPreview($"frame-ancestors {P} https://x.example", true), GateFramingRewrite.Preview(unreadable, GateFraming.OnlyHomePort, P, ["https://x.example"]));
        Assert.Null(GateFramingRewrite.Preview(unreadable, GateFraming.AllowHomePort, P, []));
    }

    private static IHeaderDictionary Headers(string? xfo, string? csp)
    {
        IHeaderDictionary headers = new HeaderDictionary();
        if (xfo is not null)
        {
            headers.XFrameOptions = xfo;
        }

        if (csp is not null)
        {
            headers.ContentSecurityPolicy = csp;
        }

        return headers;
    }
}

/// <summary>HomePort with the gate on, a backend whose headers each test picks, and three apps: allow, only, and the default.</summary>
public sealed class GateFramingFixture : IAsyncLifetime
{
    public const string PublicUrl = "https://portal.example.com";
    public const string HomePortAncestor = "https://dash.example.com";

    public GateBackend Backend { get; private set; } = null!;

    public HomePortFactory Factory { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    public Dictionary<string, int> Apps { get; } = [];

    public async ValueTask InitializeAsync()
    {
        Backend = await GateBackend.StartAsync();
        Factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain), ("HomePort:FrameAncestors:0", HomePortAncestor)] };
        Client = Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        // Paths mode with nothing under /x protected: no sign-in needed for these tests.
        GatedApp App(string host, Action<GatedApp>? configure = null)
        {
            var app = new GatedApp { Host = host, BackendUrl = Backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, PathPrefixes = ["/admin"], MinGroupId = GroupLevels.User };
            configure?.Invoke(app);
            return app;
        }

        await Factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
            db.GatedApps.AddRange(
                App("allow.example.com", a => (a.Framing, a.ExtraFrameAncestors, a.FixHttpRedirects) = (GateFraming.AllowHomePort, ["https://extra.example.com"], true)),
                App("only.example.com", a => a.Framing = GateFraming.OnlyHomePort),
                App("decide.example.com"));
            await db.SaveChangesAsync();
            foreach (var app in await db.GatedApps.ToListAsync())
            {
                Apps[app.Host] = app.Id;
            }
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public sealed class GateFramingTests(GateFramingFixture fixture) : IClassFixture<GateFramingFixture>
{
    private const string Refusing = "h=X-Frame-Options:DENY&h=Content-Security-Policy:default-src%20'self';%20frame-ancestors%20'none'";
    private const string Allowed = $"frame-ancestors {GateFramingFixture.PublicUrl} https://extra.example.com {GateFramingFixture.HomePortAncestor}";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("GET", 200)]
    [InlineData("GET", 302)]
    [InlineData("GET", 304)]
    [InlineData("GET", 404)]
    [InlineData("HEAD", 200)]
    public async Task Every_answer_of_an_allowed_app_is_rewritten_for_homeport_and_its_frame_ancestors(string method, int status)
    {
        using var response = await SendAsync("allow.example.com", $"/x?{Refusing}&status={status}", method);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal($"default-src 'self'; {Allowed}", Header(response, "Content-Security-Policy"));
        Assert.Equal("DENY", Header(response, "X-Frame-Options"));
    }

    [Fact]
    public async Task Apps_are_left_alone_by_default_and_only_homeport_adds_its_policy_to_apps_that_say_nothing()
    {
        using var decide = await SendAsync("decide.example.com", $"/x?{Refusing}");
        using var silentAllow = await SendAsync("allow.example.com", "/x");
        using var silentOnly = await SendAsync("only.example.com", "/x");
        using var portal = await SendAsync("portal.example.com", "/healthz");

        Assert.Equal("default-src 'self'; frame-ancestors 'none'", Header(decide, "Content-Security-Policy"));
        Assert.Null(Header(silentAllow, "Content-Security-Policy"));
        Assert.Equal($"frame-ancestors 'self' {GateFramingFixture.PublicUrl} {GateFramingFixture.HomePortAncestor}", Header(silentOnly, "Content-Security-Policy"));
        // HomePort's own host is never an app: its own policy, untouched.
        Assert.Equal(SecurityHeaders.BuildContentSecurityPolicy([GateFramingFixture.HomePortAncestor]), Header(portal, "Content-Security-Policy"));
    }

    [Fact]
    public async Task Http_redirects_to_the_app_become_https_only_on_https_requests_and_only_where_turned_on()
    {
        const string Redirect = "/x?status=302&h=Location:http://allow.example.com/login";

        using var https = await SendAsync("allow.example.com", Redirect);
        using var http = await SendAsync("allow.example.com", Redirect, https: false);
        using var otherHost = await SendAsync("allow.example.com", "/x?status=302&h=Location:http://other.example.com/login");
        using var off = await SendAsync("decide.example.com", "/x?status=302&h=Location:http://decide.example.com/login");

        Assert.Equal("https://allow.example.com/login", https.Headers.Location?.OriginalString);
        Assert.Equal("http://allow.example.com/login", http.Headers.Location?.OriginalString);
        Assert.Equal("http://other.example.com/login", otherHost.Headers.Location?.OriginalString);
        Assert.Equal("http://decide.example.com/login", off.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task An_apps_server_can_never_set_homeports_cookies_and_each_attempt_is_counted()
    {
        var issues = fixture.Factory.Services.GetRequiredService<GateResponseIssues>();
        var app = fixture.Apps["decide.example.com"];
        var before = issues.ThisHour(app, GateIssue.DroppedCookie);

        using var response = await SendAsync("decide.example.com",
            $"/x?h=Set-Cookie:{AuthSetup.CookieName}=planted;%20Domain=.example.com&h=Set-Cookie:HomePort_SessionC1=x&h=Set-Cookie:SonarrAuth=ok;%20HttpOnly");

        Assert.Equal(["SonarrAuth=ok; HttpOnly"], response.Headers.GetValues("Set-Cookie"));
        Assert.Equal(before + 2, issues.ThisHour(app, GateIssue.DroppedCookie));
    }

    [Fact]
    public async Task An_unreadable_policy_is_kept_and_counted_and_only_homeport_adds_its_own()
    {
        var issues = fixture.Factory.Services.GetRequiredService<GateResponseIssues>();
        var app = fixture.Apps["only.example.com"];
        var before = issues.ThisHour(app, GateIssue.UnreadablePolicy);

        using var response = await SendAsync("only.example.com", "/x?h=Content-Security-Policy:fr@me-ancestors%20'none'");

        Assert.Equal($"fr@me-ancestors 'none', frame-ancestors 'self' {GateFramingFixture.PublicUrl} {GateFramingFixture.HomePortAncestor}", Header(response, "Content-Security-Policy"));
        Assert.Equal(before + 1, issues.ThisHour(app, GateIssue.UnreadablePolicy));
    }

    [Fact]
    public async Task Hosts_that_refuse_homeports_frame_are_remembered_only_from_signed_in_framed_pages()
    {
        var hints = fixture.Factory.Services.GetRequiredService<GateFrameHints>();
        var session = await SessionAsync();
        (string, string)[] guest = [("Sec-Fetch-Dest", "iframe")];
        (string, string)[] signedIn = [("Sec-Fetch-Dest", "iframe"), ("Cookie", session)];
        const string RefusingPage = "/x?type=text/html&h=X-Frame-Options:SAMEORIGIN";

        // Nothing a guest, a non-frame load, a redirect, an error or a non-page answer sends sets the hint.
        (await SendAsync("decide.example.com", RefusingPage, headers: guest)).Dispose();
        (await SendAsync("decide.example.com", RefusingPage, headers: [("Cookie", session)])).Dispose();
        (await SendAsync("decide.example.com", RefusingPage + "&status=302", headers: signedIn)).Dispose();
        (await SendAsync("decide.example.com", RefusingPage + "&status=404", headers: signedIn)).Dispose();
        (await SendAsync("decide.example.com", "/x?h=X-Frame-Options:SAMEORIGIN", headers: signedIn)).Dispose();
        Assert.False(hints.IsBlocked("decide.example.com"));

        (await SendAsync("decide.example.com", RefusingPage, headers: signedIn)).Dispose();
        (await SendAsync("allow.example.com", $"/x?type=text/html&{Refusing}", headers: signedIn)).Dispose();
        Assert.True(hints.IsBlocked("decide.example.com"));
        Assert.True(hints.IsBlockedUrl("https://Decide.example.com:443/calendar"));
        Assert.False(hints.IsBlocked("allow.example.com"));
        Assert.False(hints.IsBlockedUrl("not a url"));

        // Nor can a guest or an error page clear it; a signed-in page that passes does.
        (await SendAsync("decide.example.com", "/x?type=text/html", headers: guest)).Dispose();
        (await SendAsync("decide.example.com", "/x?type=text/html&status=404", headers: signedIn)).Dispose();
        Assert.True(hints.IsBlocked("decide.example.com"));
        (await SendAsync("decide.example.com", "/x?type=text/html", headers: signedIn)).Dispose();
        Assert.False(hints.IsBlocked("decide.example.com"));
    }

    [Fact]
    public async Task A_gated_apps_refusal_is_used_by_the_portal_before_the_frame_loads()
    {
        var tab = new Tab { Name = "Gate Hint Portal", Url = "https://decide.example.com/calendar", Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.Guest };
        await fixture.Factory.UpdateAsync(async db => { db.Tabs.Add(tab); await db.SaveChangesAsync(Cancel); });
        var session = await SessionAsync();
        (string, string)[] signedIn = [("Sec-Fetch-Dest", "iframe"), ("Cookie", session)];
        try
        {
            (await SendAsync("decide.example.com", "/x?type=text/html&h=X-Frame-Options:SAMEORIGIN", headers: signedIn)).Dispose();
            using var portal = await SendAsync("portal.example.com", "/tab/Gate%20Hint%20Portal");
            var html = await portal.Content.ReadAsStringAsync(Cancel);
            Assert.Contains("aria-label=\"Gate Hint Portal\" data-frame-hint=\"blocked\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("src=\"https://decide.example.com/calendar\"", html.Replace("data-src=", "data-x=", StringComparison.Ordinal), StringComparison.Ordinal);
        }
        finally
        {
            (await SendAsync("decide.example.com", "/x?type=text/html", headers: signedIn)).Dispose();
            await fixture.Factory.UpdateAsync(async db => { db.Tabs.Remove(tab); await db.SaveChangesAsync(Cancel); });
        }
    }

    [Fact]
    public async Task Path_mode_hints_are_kept_per_route_on_the_portal_host()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", GateFramingFixture.PublicUrl), ("HomePort:AdditionalHosts:0", "alias.example.com")] };
        await factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Cancel);
            db.GatedApps.AddRange(
                new GatedApp { Host = "portal.example.com", PathPrefix = "/frame-one", BackendUrl = "http://192.168.1.10/", SameOriginConfirmed = true },
                new GatedApp { Host = "portal.example.com", PathPrefix = "/frame-two", BackendUrl = "http://192.168.1.11/", SameOriginConfirmed = true });
            await db.SaveChangesAsync(Cancel);
        });
        var config = factory.Services.GetRequiredService<GateConfig>();
        await config.ReloadAsync(Cancel);
        var hints = factory.Services.GetRequiredService<GateFrameHints>();
        var first = config.MatchPath("/frame-one/page")!;
        var second = config.MatchPath("/frame-two/page")!;
        var portal = new Uri(GateFramingFixture.PublicUrl);
        Assert.NotNull(first);
        Assert.NotNull(second);
        hints.Record(first, true);
        hints.Record(second, true);
        Assert.True(hints.IsBlockedUrl("/frame-one/page", portal));
        Assert.True(hints.IsBlockedUrl("https://portal.example.com/frame-two/page", portal));
        Assert.False(hints.IsBlockedUrl("https://other.example.com/frame-two/page", portal));
        Assert.False(hints.IsBlockedUrl("https://alias.example.com/frame-one/page", new Uri("https://alias.example.com")));
        hints.Record(first, false);
        Assert.False(hints.IsBlockedUrl("/frame-one/page", portal));
        Assert.True(hints.IsBlockedUrl("/frame-two/page", portal));
    }

    [Fact]
    public async Task A_path_mode_same_origin_response_never_records_a_refusal()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", GateFramingFixture.PublicUrl), ("HomePort:AdditionalHosts:0", "alias.example.com")] };
        await factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Cancel);
            db.GatedApps.Add(new GatedApp { Host = "portal.example.com", PathPrefix = "/frame-path", BackendUrl = fixture.Backend.Url, AllowLocalBackend = true, SameOriginConfirmed = true, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        var user = await factory.AddUserAsync("path-framer", GroupLevels.User);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var signIn = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var cookie = SigninFixture.OverHttps(SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
        foreach (var header in new[] { "X-Frame-Options:SAMEORIGIN", "Content-Security-Policy:frame-ancestors%20'self'" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/frame-path/x?type=text/html&h={header}", UriKind.Relative));
            request.Headers.Host = "portal.example.com";
            request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("Sec-Fetch-Dest", "iframe");
            request.Headers.Add("Cookie", cookie);
            using var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(factory.Services.GetRequiredService<GateFrameHints>().IsBlockedUrl("/frame-path/x", new Uri(GateFramingFixture.PublicUrl)));
        }
        using var alias = new HttpRequestMessage(HttpMethod.Get, new Uri("/frame-path/x?type=text/html&h=X-Frame-Options:SAMEORIGIN", UriKind.Relative));
        alias.Headers.Host = "alias.example.com";
        alias.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        alias.Headers.Add("X-Forwarded-Proto", "https");
        alias.Headers.Add("Sec-Fetch-Dest", "iframe");
        alias.Headers.Add("Cookie", cookie);
        using var aliasResponse = await client.SendAsync(alias, Cancel);
        Assert.Equal(HttpStatusCode.OK, aliasResponse.StatusCode);
        Assert.False(factory.Services.GetRequiredService<GateFrameHints>().IsBlockedUrl("/frame-path/x", new Uri(GateFramingFixture.PublicUrl)));
    }

    [Fact]
    public async Task A_304_only_has_the_policies_it_carries_rewritten_and_never_gets_a_new_one()
    {
        using var bare = await SendAsync("only.example.com", "/x?status=304");
        using var withPolicy = await SendAsync("only.example.com", "/x?status=304&h=Content-Security-Policy:default-src%20'self';%20frame-ancestors%20'none'");
        using var full = await SendAsync("only.example.com", "/x");
        using var head = await SendAsync("only.example.com", "/x", "HEAD");

        Assert.Equal(HttpStatusCode.NotModified, bare.StatusCode);
        Assert.Null(Header(bare, "Content-Security-Policy"));
        Assert.Equal($"default-src 'self'; frame-ancestors {GateFramingFixture.PublicUrl} {GateFramingFixture.HomePortAncestor}", Header(withPolicy, "Content-Security-Policy"));
        Assert.Equal($"frame-ancestors 'self' {GateFramingFixture.PublicUrl} {GateFramingFixture.HomePortAncestor}", Header(full, "Content-Security-Policy"));
        // A HEAD answer can update a stored GET's headers too.
        Assert.Null(Header(head, "Content-Security-Policy"));
    }

    [Fact]
    public async Task An_ipv6_public_url_keeps_every_gated_app_running_with_a_bracketed_origin()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://[2001:db8::1]/")] };
        await factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
            db.GatedApps.AddRange(
                new GatedApp { Host = "plain.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, PathPrefixes = ["/admin"] },
                new GatedApp { Host = "framed.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Paths, PathPrefixes = ["/admin"], Framing = GateFraming.OnlyHomePort });
            await db.SaveChangesAsync();
        });
        var config = factory.Services.GetRequiredService<GateConfig>();
        await config.ReloadAsync(Cancel);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/x", UriKind.Relative));
        request.Headers.Host = "framed.example.com";
        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal("https://[2001:db8::1]", config.PortalOrigin);
        Assert.Equal(2, config.Routes.Count);
        Assert.Equal("frame-ancestors 'self' https://[2001:db8::1]", Header(response, "Content-Security-Policy"));
    }

    [Fact]
    public async Task A_framing_choice_tags_the_apps_validators_so_a_settings_change_never_ends_in_a_stale_304()
    {
        var tag = fixture.Factory.Services.GetRequiredService<GateConfig>().Match(new HostString("allow.example.com"))!.ValidatorTag!;
        const string Validators = "/x?h=ETag:%22v1%22&h=Last-Modified:Sat,%2019%20Dec%202026%2001:00:00%20GMT";

        using var framed = await SendAsync("allow.example.com", Validators);
        using var decide = await SendAsync("decide.example.com", Validators);

        Assert.Equal($"\"v1-hpf{tag}\"", framed.Headers.ETag?.Tag);
        Assert.Null(framed.Content.Headers.LastModified);
        Assert.Equal("\"v1\"", decide.Headers.ETag?.Tag);
        Assert.NotNull(decide.Content.Headers.LastModified);

        // The app sees its own tag back only from a copy made under the current settings, and never a date.
        Assert.Equal("\"v1\"", await SeenAsync("allow.example.com", "If-None-Match", $"\"v1-hpf{tag}\""));
        Assert.Null(await SeenAsync("allow.example.com", "If-None-Match", "\"v1\""));
        Assert.Null(await SeenAsync("allow.example.com", "If-Modified-Since", "Sat, 19 Dec 2026 01:00:00 GMT"));
        Assert.Null(await SeenAsync("decide.example.com", "If-None-Match", $"\"v1-hpf{tag}\""));
        Assert.Equal("\"v1\"", await SeenAsync("decide.example.com", "If-None-Match", "\"v1\""));
        // An app's own unquoted validator still reaches it while the app decides.
        Assert.Equal("v1", await SeenAsync("decide.example.com", "If-None-Match", "v1"));

        // A resumed download whose copy came from other settings gets the whole page, not a part spliced onto it.
        using var staleRange = await SendAsync("allow.example.com", "/x", headers: [("Range", "bytes=10-"), ("If-Range", "\"v1-hpf00000000\"")]);
        var seen = System.Text.Json.JsonElement.Parse(await staleRange.Content.ReadAsStringAsync(Cancel)).GetProperty("headers");
        Assert.False(seen.TryGetProperty("range", out _));
        Assert.False(seen.TryGetProperty("if-range", out _));
    }

    private async Task<string?> SeenAsync(string host, string name, string value)
    {
        using var response = await SendAsync(host, "/x", headers: [(name, value)]);
        using var echo = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        return echo.RootElement.GetProperty("headers").TryGetProperty(name.ToLowerInvariant(), out var seen) ? seen.GetString() : null;
    }

    private async Task<string> SessionAsync()
    {
        var user = await fixture.Factory.AddUserAsync("framer-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        using var response = await fixture.Client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        response.EnsureSuccessStatusCode();
        return SigninFixture.OverHttps(SigninFixture.SetCookies(response).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
    }
    private async Task<HttpResponseMessage> SendAsync(string host, string path, string method = "GET", bool https = true, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "127.0.0.1");
        if (https)
        {
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return await fixture.Client.SendAsync(request, Cancel);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null;
}

public sealed class GateFramingAdminTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Framing_settings_are_checked_saved_and_audited_with_the_old_and_new_choice()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };
        var admin = await factory.AddUserAsync("framing-admin", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        var form = new GateAppForm { Host = "grafana.example.com", BackendUrl = "http://192.168.1.10:3000" };

        Assert.Null(await SaveAsync(form));
        var app = await factory.QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == "grafana.example.com", Cancel));
        Assert.Equal(GateFraming.AppDecides, app.Framing);
        Assert.False(app.FixHttpRedirects);

        var edited = GateAdmin.ToForm(app, new HashSet<int>(), new HashSet<int>());
        (edited.Framing, edited.ExtraFrameAncestors, edited.FixHttpRedirects) = (GateFraming.OnlyHomePort, "https://user@ha.example.com", true);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await SaveAsync(edited))?.Status);
        edited.ExtraFrameAncestors = "https://ha.example.com/lovelace";
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await SaveAsync(edited))?.Status);
        edited.ExtraFrameAncestors = "HTTPS://HA.example.com/, https://ha.example.com";
        Assert.Null(await SaveAsync(edited));

        var saved = await factory.QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Id == app.Id, Cancel));
        var detail = await factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == "gate.app.update").Select(a => a.Detail).SingleAsync(Cancel));
        Assert.Equal(GateFraming.OnlyHomePort, saved.Framing);
        Assert.Equal(["https://ha.example.com"], saved.ExtraFrameAncestors);
        Assert.True(saved.FixHttpRedirects);
        Assert.Contains("Framing (AppDecides -> OnlyHomePort)", detail, StringComparison.Ordinal);
        Assert.Contains("ExtraFrameAncestors", detail, StringComparison.Ordinal);
        Assert.Contains("FixHttpRedirects", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("ha.example.com", detail, StringComparison.Ordinal);

        // Cookie forwarding: names are checked (never HomePort's own), saved and audited without the names themselves.
        var cookies = GateAdmin.ToForm(saved, new HashSet<int>(), new HashSet<int>());
        (cookies.ForwardCookies, cookies.CookieAllowList) = (GateCookieForwarding.OnlyNamed, "SonarrAuth, homeport_session");
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await SaveAsync(cookies))?.Status);
        cookies.CookieAllowList = "SonarrAuth app_*";
        Assert.Null(await SaveAsync(cookies));
        var named = await factory.QueryAsync(db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Id == app.Id, Cancel));
        var cookieDetail = await factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Action == "gate.app.update").OrderByDescending(a => a.Id).Select(a => a.Detail).FirstAsync(Cancel));
        Assert.Equal(GateCookieForwarding.OnlyNamed, named.ForwardCookies);
        Assert.Equal(["SonarrAuth", "app_*"], named.CookieAllowList);
        Assert.Contains("ForwardCookies (All -> OnlyNamed)", cookieDetail, StringComparison.Ordinal);
        Assert.Contains("CookieAllowList", cookieDetail, StringComparison.Ordinal);
        Assert.DoesNotContain("SonarrAuth", cookieDetail, StringComparison.Ordinal);
        Assert.Equal("SonarrAuth, app_*", GateAdmin.ToForm(named, new HashSet<int>(), new HashSet<int>()).CookieAllowList);

        async Task<AdminError?> SaveAsync(GateAppForm form)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            return await AdminWrite.RunAsync(db, () => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done), Cancel);
        }
    }
}
