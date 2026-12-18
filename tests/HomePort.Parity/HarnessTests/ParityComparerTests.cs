using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>The comparison logic itself; these run everywhere, without Docker.</summary>
public sealed class ParityComparerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 5, 29, 1, TimeSpan.Zero);

    [Fact]
    public void Same_envelope_and_shape_with_different_volatile_values_passes()
    {
        var baseline = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"uid":"a1b2c","groupID":4,"tabs":[{"id":1,"enabled":"1"}]}}}""");
        var homePort = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"uid":"zz9zz","groupID":"4","tabs":[{"id":7,"enabled":true}]}}}""");

        Assert.Empty(ParityComparer.Compare(baseline, homePort, ParityRules.Default));
    }

    [Fact]
    public void Status_message_and_missing_or_extra_fields_are_reported()
    {
        var baseline = Snapshot(401, """{"response":{"result":"error","message":"Not Authorized","data":{"user":"Guest"}}}""");
        var homePort = Snapshot(403, """{"response":{"result":"error","message":"Forbidden","data":{"name":"Guest"}}}""");

        var differences = ParityComparer.Compare(baseline, homePort, ParityRules.Default);

        Assert.Contains("status: 401 vs 403", differences);
        Assert.Contains("response.message: 'Not Authorized' vs 'Forbidden'", differences);
        Assert.Contains("$.response.data.user: missing in HomePort", differences);
        Assert.Contains("$.response.data.name: only in HomePort", differences);
    }

    [Fact]
    public void Kinds_must_match_and_values_only_where_asked()
    {
        var baseline = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"action":"launch","list":[]}}}""");
        var homePort = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"action":"wizard","list":{}}}}""");

        var differences = ParityComparer.Compare(baseline, homePort, new() { SameValues = ["response.data.action"] });

        Assert.Equal(["$.response.data.list: array vs object", "response.data.action: \"launch\" vs \"wizard\""], differences);
    }

    [Fact]
    public void Divergence_allows_omitted_secret_fields_and_a_documented_status()
    {
        var baseline = Snapshot(200, """{"response":{"result":"success","message":null,"data":[{"username":"alice","password":"$2y$10$x"}]}}""");
        var homePort = Snapshot(200, """{"response":{"result":"success","message":null,"data":[{"username":"alice"}]}}""");
        var refused = Snapshot(403, """{"response":{"result":"error","message":"Antiforgery","data":null}}""");

        Assert.NotEmpty(ParityComparer.Compare(baseline, homePort, ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(baseline, homePort, new() { Divergences = [KnownDivergences.NoSecretsInApi] }));
        Assert.Empty(ParityComparer.Compare(Snapshot(401, refused.Body), refused, new() { Divergences = [KnownDivergences.CsrfInsteadOfFormKey] }));
    }

    [Fact]
    public void Homeport_exposing_a_secret_field_or_hash_fails_even_with_the_divergence()
    {
        var baseline = Snapshot(200, """{"response":{"result":"success","message":null,"data":[{"username":"alice","password":"$2y$10$x"}]}}""");
        var homePort = Snapshot(200, """{"response":{"result":"success","message":null,"data":[{"username":"alice","password":"$2y$10$x","note":"AQAAAAIAAYagAAAAEJ"}]}}""");

        var differences = ParityComparer.Compare(baseline, homePort, new() { Divergences = [KnownDivergences.NoSecretsInApi] });

        Assert.Contains("$.response.data[0].password: HomePort must never return this field (auth-and-sso.md §9.2)", differences);
        Assert.Contains("$.response.data[0].note: HomePort returned what looks like a password hash or 2FA secret (auth-and-sso.md §9.2)", differences);
    }

    [Fact]
    public void Allowed_status_skips_the_body_when_both_sides_answer_it_but_still_compares_cookies()
    {
        var baseline = Snapshot(401, """{"response":{"result":"error","message":"Not authorized for current Route: /api/v2/tabs","data":null}}""");
        var homePort = Snapshot(401, null, "lockout=1; path=/") with { Body = "CSRF check failed", MediaType = "text/plain" };
        var rules = new ParityRules { Divergences = [KnownDivergences.CsrfInsteadOfFormKey] };

        Assert.NotEmpty(ParityComparer.Compare(baseline, homePort with { Cookies = [] }, ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(baseline, homePort with { Cookies = [] }, rules));
        Assert.Equal(
            ["cookie lockout: HomePort sent (domain=none, path=/, httponly=False, secure=False, samesite=none, lifetime=session), baseline didn't"],
            ParityComparer.Compare(baseline, homePort, rules));
    }

    [Fact]
    public void Strings_match_strings_whatever_they_hold_and_only_number_like_values_cross_kinds()
    {
        var baseline = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"uid":"12345","id":"7","name":"abc"}}}""");
        var homePort = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"uid":"a1b2c","id":7,"name":5}}}""");

        Assert.Equal(["$.response.data.name: string vs number"], ParityComparer.Compare(baseline, homePort, ParityRules.Default));
    }

    [Fact]
    public void Owner_label_round_trips_and_matches_only_this_host_and_a_live_owner()
    {
        var current = ContainerOwner.Current;

        var parsed = ContainerOwner.Parse(current.ToString());

        Assert.NotNull(parsed);
        Assert.Equal(current, parsed);
        Assert.True(parsed.IsThisHost);
        Assert.True(parsed.IsRunning);
        Assert.False((current with { Host = current.Host + "-elsewhere" }).IsThisHost);
        Assert.False((current with { Boot = "a-different-boot" }).IsThisHost);
        Assert.False((current with { StartTime = 1 }).IsRunning);
        Assert.False((current with { ProcessId = int.MaxValue }).IsRunning);
        Assert.Null(ContainerOwner.Parse("12345:1797571741"));
        Assert.Null(ContainerOwner.Parse("|1|2|3"));
        Assert.Null(ContainerOwner.Parse("host||2|3"));
    }

    [Fact]
    public void Boot_ids_compare_exactly_and_windows_boot_times_within_a_minute()
    {
        const string BootId = "3f1c2a8e-5b7d-4c11-9a0e-2d6f8b9c1e47";

        Assert.True(ContainerOwner.SameBoot(BootId, BootId, tolerant: false));
        Assert.False(ContainerOwner.SameBoot(BootId, "3f1c2a8e-5b7d-4c11-9a0e-2d6f8b9c1e48", tolerant: false));
        Assert.False(ContainerOwner.SameBoot("1765432100", "1765432130", tolerant: false));
        Assert.True(ContainerOwner.SameBoot("1765432100", "1765432130", tolerant: true));
        Assert.False(ContainerOwner.SameBoot("1765432100", "1765435700", tolerant: true));
        Assert.False(ContainerOwner.SameBoot(BootId, "1765432100", tolerant: true));
        Assert.Equal("1765432100", ContainerOwner.ParseMacBootTime("{ sec = 1765432100, usec = 452113 } Thu Dec 11 05:48:20 2025"));
        Assert.Null(ContainerOwner.ParseMacBootTime("kern.boottime: unknown"));
    }

    [Fact]
    public void Linux_boot_identity_includes_the_pid_namespace()
    {
        const string BootId = "3f1c2a8e-5b7d-4c11-9a0e-2d6f8b9c1e47";
        var host = ContainerOwner.LinuxBoot(BootId, "pid:[4026531836]");

        Assert.Equal($"{BootId}:pid:[4026531836]", host);
        Assert.True(ContainerOwner.SameBoot(host!, $"{BootId}:pid:[4026531836]", tolerant: false));
        Assert.False(ContainerOwner.SameBoot(host!, ContainerOwner.LinuxBoot(BootId, "pid:[4026532201]")!, tolerant: false));
        Assert.Null(ContainerOwner.LinuxBoot(BootId, null));
        Assert.Null(ContainerOwner.LinuxBoot(null, "pid:[4026531836]"));

        var owner = new ContainerOwner("builder", host!, 42, 1765432100);
        Assert.Equal(owner, ContainerOwner.Parse(owner.ToString()));
    }

    [Fact]
    public void Samesite_none_is_never_stricter_than_no_samesite()
    {
        var baseline = Snapshot(200, null, "organizr_token_u=a; path=/");
        var rules = new ParityRules { Divergences = [KnownDivergences.HardenedSessionCookie] };

        Assert.NotEmpty(ParityComparer.Compare(baseline, Snapshot(200, null, "organizr_token_u=a; path=/; samesite=none"), rules));
        Assert.Empty(ParityComparer.Compare(baseline, Snapshot(200, null, "organizr_token_u=a; path=/; samesite=lax"), rules));
        Assert.Empty(ParityComparer.Compare(baseline, Snapshot(200, null, "organizr_token_u=a; path=/; samesite=strict"), rules));
    }

    [Fact]
    public void Array_empty_on_one_side_only_is_reported()
    {
        var withTabs = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"tabs":[{"name":"Welcome"}],"warnings":[]}}}""");
        var withoutTabs = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"tabs":[],"warnings":[]}}}""");

        Assert.Equal(["$.response.data.tabs: empty in HomePort"], ParityComparer.Compare(withTabs, withoutTabs, ParityRules.Default));
        Assert.Equal(["$.response.data.tabs: empty in baseline"], ParityComparer.Compare(withoutTabs, withTabs, ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(withoutTabs, withoutTabs, ParityRules.Default));
    }

    [Fact]
    public void Organizr_cookie_pair_matches_one_hardened_cookie_only_with_the_divergence()
    {
        var baseline = Snapshot(200, null,
            "organizr_token_u=a.b.c; expires=Sat, 19-Dec-2026 05:29:01 GMT; path=/",
            "organizr_token_u=a.b.c; expires=Sat, 19-Dec-2026 05:29:01 GMT; path=/",
            "organizr_user_uuid=1234; expires=Fri, 25-Dec-2026 05:29:00 GMT; path=/",
            "PHPSESSID=abc; path=/; HttpOnly; SameSite=Lax");
        var homePort = Snapshot(200, null,
            "organizr_token_u=x.y.z; expires=Sat, 19 Dec 2026 05:30:00 GMT; path=/; httponly",
            "homeport_session=chunk; path=/; samesite=lax; httponly");

        Assert.Equal(
            ["cookie organizr_token_u: baseline sent (domain=none, path=/, httponly=False, secure=False, samesite=none, lifetime=1440 min), HomePort didn't",
             "cookie organizr_token_u: HomePort sent (domain=none, path=/, httponly=True, secure=False, samesite=none, lifetime=1441 min), baseline didn't"],
            ParityComparer.Compare(baseline, homePort, ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(baseline, homePort, new() { Divergences = [KnownDivergences.HardenedSessionCookie] }));
    }

    [Fact]
    public void Cookie_lifetime_and_deletion_are_compared()
    {
        var baseline = Snapshot(200, null,
            "organizr_token_u=a; expires=Fri, 25-Dec-2026 05:29:01 GMT; path=/",
            "mpt=deleted; expires=Fri, 18-Dec-2026 04:29:01 GMT; path=/");
        var homePort = Snapshot(200, null,
            "organizr_token_u=a; max-age=86400; path=/",
            "mpt=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/");

        Assert.Equal(
            ["cookie organizr_token_u: baseline sent (domain=none, path=/, httponly=False, secure=False, samesite=none, lifetime=10080 min), HomePort didn't",
             "cookie organizr_token_u: HomePort sent (domain=none, path=/, httponly=False, secure=False, samesite=none, lifetime=1440 min), baseline didn't"],
            ParityComparer.Compare(baseline, homePort, ParityRules.Default));
    }

    [Fact]
    public void Homeport_exceptions_member_fails_even_where_the_baseline_may_send_one()
    {
        var plain = """{"response":{"result":"success","message":null,"data":null}}""";
        var withExceptions = """{"response":{"result":"success","message":null,"data":null,"exceptions":{"errors":[{"file":"/app/x.cs"}]}}}""";
        var csrf = new ParityRules { Divergences = [KnownDivergences.CsrfInsteadOfFormKey] };

        Assert.Empty(ParityComparer.Compare(Snapshot(200, withExceptions), Snapshot(200, plain), ParityRules.Default));
        Assert.Equal(
            ["$.response.exceptions: HomePort must never send this member (api/index.md, Response envelope)"],
            ParityComparer.Compare(Snapshot(200, plain), Snapshot(200, withExceptions), ParityRules.Default));
        Assert.Contains(
            "$.response.exceptions: HomePort must never send this member (api/index.md, Response envelope)",
            ParityComparer.Compare(Snapshot(401, plain), Snapshot(403, withExceptions), csrf));
    }

    [Fact]
    public void Deletions_ignore_httponly_and_samesite_but_not_path_domain_or_secure()
    {
        var baseline = Snapshot(200, null, "mpt=deleted; expires=Fri, 18-Dec-2026 04:29:01 GMT; path=/; HttpOnly");

        Assert.Empty(ParityComparer.Compare(baseline, Snapshot(200, null, "mpt=; max-age=0; path=/"), ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(baseline, Snapshot(200, null, "mpt=; max-age=0; path=/; samesite=lax"), ParityRules.Default));
        Assert.NotEmpty(ParityComparer.Compare(baseline, Snapshot(200, null, "mpt=; max-age=0; path=/; secure"), ParityRules.Default));
        Assert.NotEmpty(ParityComparer.Compare(baseline, Snapshot(200, null, "mpt=; max-age=0; path=/api"), ParityRules.Default));
        Assert.NotEmpty(ParityComparer.Compare(baseline, Snapshot(200, null, "mpt=; max-age=0; path=/; domain=.example.test"), ParityRules.Default));
    }

    [Fact]
    public void Explicit_cookie_domain_lets_one_host_only_cookie_match_the_organizr_pair()
    {
        var baseline = Snapshot(200, null,
            "organizr_token_u=a; expires=Sat, 19-Dec-2026 05:29:01 GMT; domain=.example.co.uk; path=/",
            "organizr_token_u=a; expires=Sat, 19-Dec-2026 05:29:01 GMT; domain=portal.example.co.uk; path=/");
        var homePort = Snapshot(200, null, "organizr_token_u=b; expires=Sat, 19 Dec 2026 05:29:01 GMT; path=/");

        Assert.NotEmpty(ParityComparer.Compare(baseline, homePort, ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(baseline, homePort, new() { Divergences = [KnownDivergences.ExplicitCookieDomain] }));
    }

    [Fact]
    public void Later_features_may_be_left_out_only_where_the_divergence_says()
    {
        var baseline = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"Chat":{"enabled":false},"Bookmark":{"api":"api/v2/plugins/bookmark/settings","enabled":false}}}}""");
        var homePort = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"Bookmark":{"api":false,"enabled":false}}}}""");
        var extra = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"Bookmark":{"api":false},"Chess":{}}}}""");
        var rules = new ParityRules { Divergences = [KnownDivergences.LaterPlugins] };

        Assert.Equal(["$.response.data.Chat: missing in HomePort", "$.response.data.Bookmark.api: string vs boolean"], ParityComparer.Compare(baseline, homePort, ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(baseline, homePort, rules));
        Assert.Equal(["$.response.data.Bookmark.enabled: missing in HomePort", "$.response.data.Chess: only in HomePort"], ParityComparer.Compare(baseline, extra, rules));
    }

    [Fact]
    public void An_optional_path_may_be_missing_from_either_side()
    {
        var withApi = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"Bookmark":{"api":"api/v2/plugins/bookmark/settings","enabled":false}}}}""");
        var withoutApi = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"Bookmark":{"enabled":false}}}}""");
        var rules = new ParityRules { Divergences = [KnownDivergences.LaterPlugins] };

        Assert.Equal(["$.response.data.Bookmark.api: missing in HomePort"], ParityComparer.Compare(withApi, withoutApi, ParityRules.Default));
        Assert.Empty(ParityComparer.Compare(withApi, withoutApi, rules));
        Assert.Empty(ParityComparer.Compare(withoutApi, withApi, rules));
        // Only that path: a sibling is still compared.
        var withoutEnabled = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"Bookmark":{"api":false}}}}""");
        Assert.Equal(["$.response.data.Bookmark.enabled: missing in HomePort"], ParityComparer.Compare(withApi, withoutEnabled, rules));
    }

    [Fact]
    public void An_ignored_path_must_still_be_there()
    {
        var baseline = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"settings":{"sso":{"tautulli":{"url":"https://tautulli.example.test","api":true}}}}}}""");
        var differentValue = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"settings":{"sso":{"tautulli":{"url":false,"api":false}}}}}}""");
        var withoutUrl = Snapshot(200, """{"response":{"result":"success","message":null,"data":{"settings":{"sso":{"tautulli":{"api":false}}}}}}""");
        var rules = new ParityRules { Divergences = [KnownDivergences.SsoUrlsForAllowedCallers] };

        Assert.Empty(ParityComparer.Compare(baseline, differentValue, rules));
        Assert.Equal(["$.response.data.settings.sso.tautulli.url: missing in HomePort"], ParityComparer.Compare(baseline, withoutUrl, rules));
    }

    [Fact]
    public void A_config_read_counts_only_when_it_succeeded()
    {
        Assert.True(ConfigSwitch.ReadsBack(Snapshot(200, """{"response":{"result":"success","message":null,"data":true}}"""), true));
        Assert.True(ConfigSwitch.ReadsBack(Snapshot(200, """{"response":{"result":"success","message":null,"data":null}}"""), false));
        Assert.True(ConfigSwitch.ReadsBack(Snapshot(200, """{"response":{"result":"success","message":null,"data":""}}"""), false));
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(200, """{"response":{"result":"success","message":null,"data":true}}"""), false));

        // A refused or broken read has no data either; it must never pass for a switched-off flag.
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(401, """{"response":{"result":"error","message":"Not Authorized","data":null}}"""), false));
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(500, null), false));
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(200, null), false));
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(200, """{"error":"nope"}"""), false));
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(200, """{"response":{}}"""), false));
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(200, """{"response":{"result":"success","message":null}}"""), false));
        Assert.False(ConfigSwitch.ReadsBack(Snapshot(200, """{"response":{"result":"error","message":"Something failed","data":null}}"""), false));
    }

    [Fact]
    public void Missing_cookie_path_is_the_request_directory_not_root()
    {
        Assert.Equal("/api/v2", SetCookie.Parse("a=1", "/api/v2/login").Path);
        Assert.Equal("/api/v2", SetCookie.Parse("a=1; Path=", "/api/v2/login?x=1").Path);
        Assert.Equal("/api/v2", SetCookie.Parse("a=1; Path=relative", "/api/v2/login").Path);
        Assert.Equal("/", SetCookie.Parse("a=1; Path=/", "/api/v2/login").Path);
        Assert.Equal("/", SetCookie.Parse("a=1", "/login").Path);
        Assert.Equal("/", SetCookie.Parse("a=1", "/").Path);

        // The snapshots' requests go to /api/v2/test: a cookie without a path is narrower than one with Path=/.
        Assert.NotEmpty(ParityComparer.Compare(Snapshot(200, null, "a=1; path=/"), Snapshot(200, null, "a=1"), ParityRules.Default));
    }

    [Fact]
    public void Set_cookie_reads_organizr_dates_and_attributes()
    {
        var cookie = SetCookie.Parse("organizr_token_u=a.b.c; expires=Sat, 19-Dec-2026 05:29:01 GMT; Domain=.Example.co.uk; path=/; Secure; HttpOnly; SameSite=None", "/api/v2/login");

        Assert.Equal(new SetCookie("organizr_token_u", "a.b.c", ".example.co.uk", "/", Now.AddDays(1), null, HttpOnly: true, Secure: true, "none"), cookie);
        Assert.False(cookie.IsDeletion(Now));
        Assert.True(cookie.IsDeletion(Now.AddDays(2)));
    }

    [Fact]
    public void An_empty_unexpired_cookie_is_not_a_deletion()
    {
        Assert.False(SetCookie.Parse("organizr_token_u=; Path=/", "/api/v2/logout").IsDeletion(Now));
        Assert.True(SetCookie.Parse("organizr_token_u=; Path=/; Max-Age=0", "/api/v2/logout").IsDeletion(Now));
    }

    [Fact]
    public void Config_php_puts_config_version_first_and_escapes_strings()
    {
        var install = new FakeInstall();

        var config = OrganizrInstallFiles.ConfigPhp(install, "2.1.5000");

        var lines = config.Split('\n');
        Assert.Equal(["<?php", "return [", "\t'configVersion' => '2.1.5000',", "\t'dbLocation' => '/config/www/organizr/db/',"], lines[..4]);
        Assert.Contains($"\t'uuid' => '{install.Uuid}',", lines);
        Assert.Equal(@"'it\'s a \\ test'", OrganizrInstallFiles.PhpString(@"it's a \ test"));
    }

    [Fact]
    public void Docker_port_output_gives_the_host_port()
    {
        Assert.Equal(55001, OrganizrContainer.ParsePort("127.0.0.1:55001\n"));
        Assert.Equal(55002, OrganizrContainer.ParsePort("127.0.0.1:55002\n[::1]:55002"));
    }

    private static ResponseSnapshot Snapshot(int status, string? json, params string[] cookies) => new()
    {
        Target = "test",
        RequestHost = "127.0.0.1:8080",
        Status = status,
        MediaType = json is null ? null : "application/json",
        Headers = new Dictionary<string, string>(),
        Cookies = [.. cookies.Select(c => SetCookie.Parse(c, "/api/v2/test"))],
        Body = json ?? "",
        Json = json is null ? null : JsonNode.Parse(json),
        Date = Now,
    };
}
