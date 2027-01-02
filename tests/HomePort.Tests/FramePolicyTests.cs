using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Hosting;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

public sealed class FramePolicyTests
{
    private static Tab Preset(IframeSecurity security) => new() { Name = "app", IframeSecurity = security };

    [Fact]
    public void Presets_give_their_exact_attributes()
    {
        var portal = new PortalSettings();

        Assert.Equal(
            new FramePolicy(
                "allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads allow-modals allow-top-navigation-by-user-activation",
                "fullscreen; autoplay; encrypted-media; picture-in-picture; clipboard-write",
                "no-referrer"),
            FramePolicy.For(Preset(IframeSecurity.Recommended), portal));
        Assert.Equal(new FramePolicy("allow-scripts allow-same-origin allow-forms", "fullscreen", "no-referrer", true), FramePolicy.For(Preset(IframeSecurity.Strict), portal));
        Assert.Equal(FramePolicy.Recommended, FramePolicy.For(Preset((IframeSecurity)42), portal));
        Assert.Equal(IframeSecurity.Recommended, new Tab { Name = "new" }.IframeSecurity);
    }

    [Fact]
    public void Compatible_is_the_portal_settings_without_camera_microphone_or_screen_capture()
    {
        var policy = FramePolicy.For(Preset(IframeSecurity.Compatible), new PortalSettings
        {
            Sandbox = "allow-scripts,allow-forms",
            IframeAllow = "camera,fullscreen,display-capture,microphone,geolocation",
        });

        Assert.Equal(new FramePolicy("allow-scripts allow-forms", "fullscreen; geolocation", null), policy);
        Assert.Equal(new FramePolicy(null, null, null), FramePolicy.For(Preset(IframeSecurity.Compatible), new PortalSettings { Sandbox = "", IframeAllow = "camera" }));
    }

    [Fact]
    public void Starting_custom_keeps_what_the_tab_had_including_no_sandbox_at_all()
    {
        var unsandboxed = Preset(IframeSecurity.Compatible);
        FramePolicy.StartCustom(unsandboxed, new PortalSettings { Sandbox = "", IframeAllow = "fullscreen" });
        Assert.Equal((null, "fullscreen", null), (unsandboxed.IframeSandbox, unsandboxed.IframeAllow, unsandboxed.IframeReferrerPolicy));

        var recommended = Preset(IframeSecurity.Recommended);
        FramePolicy.StartCustom(recommended, new PortalSettings());
        Assert.Equal(FramePolicy.Recommended.Sandbox, recommended.IframeSandbox);
    }

    [Fact]
    public void Custom_values_go_through_the_token_filter()
    {
        var tab = new Tab
        {
            Name = "custom",
            IframeSecurity = IframeSecurity.Custom,
            IframeSandbox = "Allow-Scripts, allow-forms;bad_token allow-forms \"onload=x\"",
            IframeAllow = "camera; geolocation *; 'self'",
            IframeReferrerPolicy = " NO-REFERRER ",
        };

        Assert.Equal(new FramePolicy("allow-scripts allow-forms", "camera; geolocation", "no-referrer", true), FramePolicy.For(tab, new PortalSettings()));

        tab.IframeSandbox = null;
        tab.IframeAllow = " ";
        tab.IframeReferrerPolicy = "unsafe-url";
        Assert.Equal(new FramePolicy(null, null, null, true), FramePolicy.For(tab, new PortalSettings()));
        tab.IframeSandbox = "";
        Assert.Equal(string.Empty, FramePolicy.For(tab, new PortalSettings()).Sandbox);
    }

    [Fact]
    public void Ticking_and_unticking_keeps_the_editor_order()
    {
        var list = FramePolicy.WithToken("allow-forms custom-token allow-scripts", "allow-same-origin", true, FramePolicy.SandboxChoices);

        Assert.Equal("allow-scripts allow-same-origin allow-forms custom-token", list);
        Assert.Equal("allow-scripts allow-forms custom-token", FramePolicy.WithToken(list, "allow-same-origin", false, FramePolicy.SandboxChoices));
        Assert.True(FramePolicy.HasToken(list, "allow-same-origin"));
    }

    [Fact]
    public void Saving_normalizes_the_custom_values()
    {
        var tab = new Tab
        {
            Name = "n",
            IframeSecurity = (IframeSecurity)9,
            IframeSandbox = "allow-scripts;ALLOW-FORMS x_y",
            IframeAllow = "camera,  camera",
            IframeReferrerPolicy = "nonsense",
        };

        TabRules.NormalizeFrameSecurity(tab);

        Assert.Equal((IframeSecurity.Recommended, "allow-scripts allow-forms", "camera", (string?)null),
            (tab.IframeSecurity, tab.IframeSandbox, tab.IframeAllow, tab.IframeReferrerPolicy));
    }

    [Fact]
    public void Restricted_features_a_tab_is_not_granted_are_denied_outright()
    {
        Assert.Equal("fullscreen; camera 'none'; microphone 'none'; display-capture 'none'; geolocation 'none'; payment 'none'; usb 'none'; autoplay 'none'; encrypted-media 'none'; picture-in-picture 'none'; clipboard-write 'none'; clipboard-read 'none'; web-share 'none'; speaker-selection 'none'",
            FramePolicy.Strict.AllowAttribute);
        Assert.Equal("camera; geolocation; microphone 'none'; display-capture 'none'; payment 'none'; usb 'none'",
            new FramePolicy("", "camera; geolocation", null).AllowAttribute);
        Assert.Equal(["camera", "geolocation"], new FramePolicy("", "camera; geolocation", null).Features);
        Assert.Contains("fullscreen 'none'", FramePolicy.For(Preset(IframeSecurity.Custom), new PortalSettings()).AllowAttribute, StringComparison.Ordinal);
        Assert.Contains("picture-in-picture 'none'", FramePolicy.For(Preset(IframeSecurity.Custom), new PortalSettings()).AllowAttribute, StringComparison.Ordinal);
    }

    [Fact]
    public void Removing_an_explicit_feature_denial_is_high_risk_even_when_grants_match()
    {
        var portal = new PortalSettings { Sandbox = "", IframeAllow = "fullscreen" };
        var before = Preset(IframeSecurity.Custom);
        before.IframeAllow = "fullscreen";
        var after = Preset(IframeSecurity.Compatible);

        Assert.Equal(FramePolicy.For(before, portal).Features, FramePolicy.For(after, portal).Features);
        Assert.True(TabRisk.LoosensFrame(before, after, portal, null));
    }

    [Fact]
    public void A_loopback_frame_without_a_reachability_answer_keeps_its_local_cover()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "src", "HomePort.Web", "wwwroot", "js", "portal.js");
            if (File.Exists(path))
            {
                var script = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
                Assert.Contains("known === 'unknown' || (coverLocal(pane, frame) && !known)", script, StringComparison.Ordinal);
                Assert.Contains("if (coverLocal(pane, frame)) {\n      fail(pane, 'local');", script, StringComparison.Ordinal);
                return;
            }
        }
        Assert.Fail("portal.js not found");
    }

    [Fact]
    public void Permissions_policy_lists_only_the_origins_whose_preset_delegates_each_feature()
    {
        var policy = SecurityHeaders.BuildPermissionsPolicy(
        [
            ("https://cam.example.test", ["camera", "fullscreen"]),
            ("https://call.example.test", ["camera", "microphone", "display-capture"]),
            ("https://cam.example.test", ["camera"]),
            ("https://plain.example.test", ["fullscreen", "autoplay"]),
        ]);

        Assert.Equal(
            "camera=(self \"https://cam.example.test\" \"https://call.example.test\"), microphone=(self \"https://call.example.test\"), " +
            "display-capture=(self \"https://call.example.test\"), geolocation=(), payment=(), usb=()",
            policy);
    }

    [Fact]
    public void Frame_sources_can_be_narrowed_to_listed_origins()
    {
        var csp = SecurityHeaders.BuildContentSecurityPolicy([], ["https://app.example.test", "https://APP.example.test/", "http://other.test:8080"]);

        Assert.Contains("frame-src 'self' https://app.example.test http://other.test:8080; ", csp, StringComparison.Ordinal);
        Assert.Contains("frame-src 'self' http: https:; ", SecurityHeaders.BuildContentSecurityPolicy([]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://user:pass@App.example.test/x", "https://app.example.test")]
    [InlineData("http://app.example.test:80/", "http://app.example.test")]
    [InlineData("https://app.example.test:8443/", "https://app.example.test:8443")]
    [InlineData("https://bücher.example.test/", "https://xn--bcher-kva.example.test")]
    [InlineData("http://[::1]:8080/", "http://[::1]:8080")]
    public void Origins_are_ascii_without_credentials(string url, string origin) =>
        Assert.Equal(origin, SecurityHeaders.Origin(new Uri(url)));

    [Fact]
    public void Frame_sources_that_are_not_origins_are_left_out()
    {
        var csp = SecurityHeaders.BuildContentSecurityPolicy([], ["https://u:p@app.example.test", "https://ok.example.test", "not an origin"]);

        Assert.Contains("frame-src 'self' https://ok.example.test; ", csp, StringComparison.Ordinal);
    }

    [Fact]
    public void Extra_frame_sources_must_be_bare_origins()
    {
        var invalid = new List<string>();
        var settings = new PortalSettings { FrameSourcesList = "https://login.example.test\nhttps://idp.example.test:8443/, https://x.test/path ftp://f.test 'unsafe-inline' https://u:p@a.test" };

        Assert.Equal(["https://login.example.test", "https://idp.example.test:8443"], settings.ExtraFrameSources(invalid));
        Assert.Equal(["https://x.test/path", "ftp://f.test", "'unsafe-inline'", "https://u:p@a.test"], invalid);
    }

    [Fact]
    public void Frame_sources_audit_says_what_changed()
    {
        var before = new PortalSettings { FrameSources = "any", FrameSourcesList = "https://a.test" };

        Assert.Equal("frameSources (any -> tabs), frameSourcesList (2 site(s))",
            PortalSettingsAdmin.FrameSourcesAudit(before, "tabs", ["https://a.test", "https://b.test"]));
        Assert.Equal("frameSources", PortalSettingsAdmin.FrameSourcesAudit(before, "any", ["https://a.test"]));
    }
}

/// <summary>The portal shell with per-tab presets, frame hints and the frame-src option. Each test uses its own group, so their tabs don't mix.</summary>
public sealed class FramePolicyShellTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public FramePolicyShellTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Tab Iframe(string name, int onlyGroup, int order, IframeSecurity security = IframeSecurity.Recommended) => new()
    {
        Name = name,
        Url = $"https://{name.ToLowerInvariant().Replace(' ', '-')}.example.test/",
        Type = TabType.Iframe,
        Enabled = true,
        GroupId = onlyGroup,
        GroupIdMax = onlyGroup,
        Order = order,
        Image = "dashboard-icons::plex",
        IframeSecurity = security,
    };

    private Task SeedAsync(params Tab[] tabs) => _factory.UpdateAsync(db =>
    {
        db.Tabs.AddRange(tabs);
        return db.SaveChangesAsync(Ct);
    });

    /// <summary>The explicit <c>'none'</c> entries a pane's <c>allow</c> ends with, as rendered (HTML-encoded quotes).</summary>
    internal static string Deny(params string[] granted) =>
        string.Concat(SecurityHeaders.RestrictedFeatures.Except(granted).Select(feature => $"; {feature} &#x27;none&#x27;"));

    private static readonly string[] ExactFeatures = ["camera", "microphone", "display-capture", "geolocation", "payment", "usb",
        "fullscreen", "autoplay", "encrypted-media", "picture-in-picture", "clipboard-write", "clipboard-read", "web-share", "speaker-selection"];

    private static string ExactDeny(params string[] granted) =>
        string.Concat(ExactFeatures.Except(granted).Select(feature => $"; {feature} &#x27;none&#x27;"));

    [Fact]
    public async Task A_same_origin_tab_is_denied_the_camera_another_tab_was_given()
    {
        var camera = Iframe("Deny Camera", GroupLevels.Admin, 1, IframeSecurity.Custom);
        camera.IframeSandbox = "allow-scripts allow-same-origin";
        camera.IframeAllow = "camera";
        var local = Iframe("Deny Local", GroupLevels.Admin, 2);
        local.Url = "/local-app/";
        await SeedAsync(camera, local);
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("deny-admin", GroupLevels.Admin));

        using var shell = await client.GetAsync(new Uri("/tab/Deny%20Local", UriKind.Relative), Ct);
        var html = await shell.Content.ReadAsStringAsync(Ct);

        // The page's policy now allows the camera for self, so the same-origin pane has to refuse it itself.
        Assert.StartsWith("camera=(self \"https://deny-camera.example.test\")", shell.Headers.GetValues("Permissions-Policy").Single(), StringComparison.Ordinal);
        Assert.Contains($"title=\"Deny Local\" data-src=\"/local-app/\" src=\"/local-app/\" data-loaded=\"true\" sandbox=\"{FramePolicy.Recommended.Sandbox}\" " +
            $"allow=\"{FramePolicy.Recommended.Allow}{Deny()}\"", html, StringComparison.Ordinal);
        Assert.Contains($"allow=\"camera{ExactDeny("camera")}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_pane_renders_its_preset_and_compatible_matches_the_old_markup_without_media()
    {
        var custom = Iframe("Preset Custom", GroupLevels.Guest, 4, IframeSecurity.Custom);
        custom.IframeSandbox = "allow-scripts allow-same-origin";
        custom.IframeAllow = "camera";
        custom.IframeReferrerPolicy = "origin";
        await SeedAsync(
            Iframe("Preset First", GroupLevels.Guest, 0),
            Iframe("Preset Compatible", GroupLevels.Guest, 1, IframeSecurity.Compatible),
            Iframe("Preset Recommended", GroupLevels.Guest, 2),
            Iframe("Preset Strict", GroupLevels.Guest, 3, IframeSecurity.Strict),
            custom);
        using var client = _factory.AnonymousClient();

        var html = await client.GetStringAsync(new Uri("/tab/Preset%20First", UriKind.Relative), Ct);

        // Today's markup for a pane that isn't open yet, minus camera, microphone and display-capture (now denied outright).
        Assert.Contains(
            "<iframe class=\"hp-frame\" title=\"Preset Compatible\" data-src=\"https://preset-compatible.example.test/\" " +
            "sandbox=\"allow-presentation allow-forms allow-same-origin allow-pointer-lock allow-scripts allow-popups allow-modals allow-top-navigation " +
            "allow-downloads allow-orientation-lock allow-popups-to-escape-sandbox allow-top-navigation-by-user-activation\" " +
            $"allow=\"fullscreen; autoplay; clipboard-read; clipboard-write; speaker-selection; web-share; encrypted-media; picture-in-picture{Deny()}\"></iframe>",
            html, StringComparison.Ordinal);
        Assert.Contains(
            "<iframe class=\"hp-frame\" title=\"Preset Recommended\" data-src=\"https://preset-recommended.example.test/\" " +
            "sandbox=\"allow-scripts allow-same-origin allow-forms allow-popups allow-popups-to-escape-sandbox allow-downloads allow-modals allow-top-navigation-by-user-activation\" " +
            $"allow=\"fullscreen; autoplay; encrypted-media; picture-in-picture; clipboard-write{Deny()}\" referrerpolicy=\"no-referrer\"></iframe>",
            html, StringComparison.Ordinal);
        Assert.Contains(
            "<iframe class=\"hp-frame\" title=\"Preset Strict\" data-src=\"https://preset-strict.example.test/\" " +
            $"sandbox=\"allow-scripts allow-same-origin allow-forms\" allow=\"fullscreen{ExactDeny("fullscreen")}\" referrerpolicy=\"no-referrer\"></iframe>",
            html, StringComparison.Ordinal);
        Assert.Contains(
            "<iframe class=\"hp-frame\" title=\"Preset Custom\" data-src=\"https://preset-custom.example.test/\" " +
            $"sandbox=\"allow-scripts allow-same-origin\" allow=\"camera{ExactDeny("camera")}\" referrerpolicy=\"origin\"></iframe>",
            html, StringComparison.Ordinal);
        Assert.Contains("src=\"https://preset-first.example.test/\" data-loaded=\"true\" sandbox=\"allow-scripts allow-same-origin", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Permissions_policy_follows_each_tabs_preset()
    {
        var call = Iframe("Policy Call", GroupLevels.PowerUser, 1, IframeSecurity.Custom);
        call.IframeSandbox = "allow-scripts allow-same-origin";
        call.IframeAllow = "camera microphone display-capture";
        await SeedAsync(
            call,
            Iframe("Policy Compatible", GroupLevels.PowerUser, 2, IframeSecurity.Compatible),
            Iframe("Policy Recommended", GroupLevels.PowerUser, 3));
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("policy-power", GroupLevels.PowerUser));

        using var shell = await client.GetAsync(new Uri("/tab/Policy%20Recommended", UriKind.Relative), Ct);

        Assert.Equal(
            "camera=(self \"https://policy-call.example.test\"), microphone=(self \"https://policy-call.example.test\"), " +
            "display-capture=(self \"https://policy-call.example.test\"), geolocation=(), payment=(), usb=()",
            shell.Headers.GetValues("Permissions-Policy").Single());
    }

    [Fact]
    public async Task A_tab_known_to_refuse_framing_gets_the_hint_and_is_not_loaded()
    {
        var refusing = Iframe("Hint Refuses", GroupLevels.User, 1);
        var fine = Iframe("Hint Fine", GroupLevels.User, 2);
        await SeedAsync(refusing, fine);
        await _factory.UpdateAsync(db => TabFrameHints.RecordAsync(db, new SettingsStore(db, TimeProvider.System), refusing.Id, refusing.Url,
            FrameCheckTests.LocalPortal, FrameVerdict.Blocked, Ct));
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("hint-user", GroupLevels.User));

        var html = await client.GetStringAsync(new Uri("/tab/Hint%20Refuses", UriKind.Relative), Ct);

        Assert.Contains("aria-label=\"Hint Refuses\" data-frame-hint=\"blocked\"", html, StringComparison.Ordinal);
        Assert.Contains("<h2 data-hp-reason=\"blocked\" hidden>Hint Refuses can't be shown inside HomePort</h2>", System.Net.WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.DoesNotContain("data-frame-recheck", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-hp-show-anyway data-hp-reason=\"down local blocked\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("src=\"https://hint-refuses", html.Replace("data-src=", "data-x=", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Hint Fine\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-label=\"Hint Fine\" data-frame-hint", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Co_admins_get_the_refusing_tab_checked_again_in_case_the_app_changed()
    {
        var refusing = Iframe("Recheck Refuses", GroupLevels.CoAdmin, 1);
        var fine = Iframe("Recheck Fine", GroupLevels.CoAdmin, 2);
        await SeedAsync(refusing, fine);
        try
        {
            await _factory.UpdateAsync(db => TabFrameHints.RecordAsync(db, new SettingsStore(db, TimeProvider.System), refusing.Id, refusing.Url,
                FrameCheckTests.LocalPortal, FrameVerdict.Blocked, Ct));
            using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("recheck-coadmin", GroupLevels.CoAdmin));

            var html = await client.GetStringAsync(new Uri("/tab/Recheck%20Refuses", UriKind.Relative), Ct);

            // portal.js runs the frame check again for this pane (it still shows the card until the check passes).
            Assert.Contains("aria-label=\"Recheck Refuses\" data-frame-hint=\"blocked\" data-frame-recheck=\"true\"", html, StringComparison.Ordinal);
            Assert.Contains("data-hp-show-anyway data-hp-reason=\"down local blocked\"", html, StringComparison.Ordinal);
            Assert.Contains("aria-label=\"Recheck Fine\" data-tab-id=", html, StringComparison.Ordinal);
        }
        finally
        {
            // Other tests here sign in as co-admins and list every tab they can see.
            await _factory.UpdateAsync(async db => await db.Tabs.Where(t => t.Id == refusing.Id || t.Id == fine.Id).ExecuteDeleteAsync(Ct));
        }
    }

    [Fact]
    public async Task Frame_sources_can_be_limited_to_the_tabs_and_a_list()
    {
        await SeedAsync(Iframe("Sources App", GroupLevels.SuperUser, 1));
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(PortalSettings.Section,
            new PortalSettings { FrameSources = PortalSettings.TabFrameSources, FrameSourcesList = "https://login.example.test\nnot an origin" }, Ct));
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("sources-super", GroupLevels.SuperUser));

        using var shell = await client.GetAsync(new Uri("/tab/Sources%20App", UriKind.Relative), Ct);
        using var other = await client.GetAsync(new Uri("/account", UriKind.Relative), Ct);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(PortalSettings.Section, new PortalSettings(), Ct));

        Assert.Contains("frame-src 'self' https://sources-app.example.test https://login.example.test; ",
            shell.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Contains("frame-src 'self' http: https:; ", other.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tab_origins_in_headers_are_ascii_and_never_carry_credentials()
    {
        var credentials = Iframe("Origin Creds", GroupLevels.CoAdmin, 1, IframeSecurity.Custom);
        credentials.Url = "https://user:secret@creds.example.test:8443/app";
        credentials.IframeAllow = "camera";
        var idn = Iframe("Origin Idn", GroupLevels.CoAdmin, 2, IframeSecurity.Custom);
        idn.Url = "https://bücher.example.test/";
        idn.IframeAllow = "camera";
        await SeedAsync(credentials, idn);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(PortalSettings.Section,
            new PortalSettings { FrameSources = PortalSettings.TabFrameSources }, Ct));
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("origin-coadmin", GroupLevels.CoAdmin));

        using var shell = await client.GetAsync(new Uri("/tab/Origin%20Creds", UriKind.Relative), Ct);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(PortalSettings.Section, new PortalSettings(), Ct));

        Assert.Equal(System.Net.HttpStatusCode.OK, shell.StatusCode);
        var csp = shell.Headers.GetValues("Content-Security-Policy").Single();
        var policy = shell.Headers.GetValues("Permissions-Policy").Single();
        Assert.Contains("frame-src 'self' https://creds.example.test:8443 https://xn--bcher-kva.example.test; ", csp, StringComparison.Ordinal);
        Assert.Contains("camera=(self \"https://creds.example.test:8443\" \"https://xn--bcher-kva.example.test\")", policy, StringComparison.Ordinal);
        Assert.All([csp, policy], header =>
        {
            Assert.DoesNotContain("secret", header, StringComparison.Ordinal);
            Assert.DoesNotContain("@", header, StringComparison.Ordinal);
            Assert.True(header.All(char.IsAscii));
        });
    }

    [Fact]
    public async Task Editing_the_security_is_named_in_the_audit()
    {
        var tab = Iframe("Audit Security", GroupLevels.User, 9);
        await SeedAsync(tab);

        var changed = await _factory.QueryAsync(async db =>
        {
            var existing = await db.Tabs.SingleAsync(t => t.Id == tab.Id, Ct);
            var edited = await db.Tabs.AsNoTracking().SingleAsync(t => t.Id == tab.Id, Ct);
            edited.IframeSecurity = IframeSecurity.Custom;
            edited.IframeAllow = "camera";
            return TabRules.ApplyEdit(db, existing, edited);
        });

        Assert.Equal(["IframeAllow", "IframeSecurity"], changed.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("any", "", "any", "", false)]
    [InlineData("tabs", "https://a.example.com", "tabs", "https://A.example.com/", false)]
    [InlineData("tabs", "https://a.example.com https://b.example.com", "tabs", "https://a.example.com", false)]
    [InlineData("any", "https://a.example.com", "tabs", "https://a.example.com", false)]
    [InlineData("tabs", "https://a.example.com", "tabs", "https://a.example.com https://b.example.com", true)]
    [InlineData("tabs", "", "any", "", true)]
    public void Only_another_site_in_the_portals_frames_asks(string before, string sites, string after, string newSites, bool asks) =>
        Assert.Equal(asks, PortalSettingsAdmin.AllowsMoreFrames(
            new PortalSettings { FrameSources = before, FrameSourcesList = sites }, new PortalSettings { FrameSources = after, FrameSourcesList = newSites }));
}
