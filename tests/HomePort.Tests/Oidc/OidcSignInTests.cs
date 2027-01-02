using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Avatars;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;

namespace HomePort.Tests.Oidc;

public sealed class OidcSignInTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task Authorize_redirects_to_the_provider_with_pkce_state_and_nonce()
    {
        await _test.ConfigureAsync();
        using var client = _test.Client();

        var url = await OidcTestApp.StartAsync(client);
        var query = QueryHelpers.ParseQuery(url.Query);

        Assert.StartsWith(FakeIdp.Issuer + "/authorize?", url.ToString(), StringComparison.Ordinal);
        Assert.Equal("http://localhost/api/v2/oidc/keycloak/callback", query["redirect_uri"].ToString());
        Assert.Equal("openid profile email", query["scope"].ToString());
        Assert.Matches("^[0-9a-f]{32}$", query["state"].ToString());
        Assert.Matches("^[0-9a-f]{32}$", query["nonce"].ToString());
        Assert.Matches("^[A-Za-z0-9_-]{43}$", query["code_challenge"].ToString());
    }

    [Fact]
    public async Task A_provider_counts_as_tried_from_a_sign_in_until_its_settings_change()
    {
        await _test.ConfigureAsync();
        _test.Idp.Claims["email_verified"] = true;
        using var client = _test.Client();
        Assert.Empty(await _test.WithDbAsync(db => OidcTried.ReadAsync(db, Ct)));

        using var response = await _test.SignInAsync(client);
        Assert.Equal(["keycloak"], await _test.WithDbAsync(db => OidcTried.ReadAsync(db, Ct)));

        _test.Time.Offset += TimeSpan.FromMinutes(1);
        await _test.ConfigureAsync(provider: p => p.ClientId = "another-client");
        Assert.Empty(await _test.WithDbAsync(db => OidcTried.ReadAsync(db, Ct)));
    }

    [Fact]
    public async Task A_first_sign_in_creates_the_user_links_the_subject_and_starts_a_session()
    {
        await _test.ConfigureAsync();
        _test.Idp.Claims["picture"] = "https://idp.test/alice.png";
        // A new account only takes an address the provider vouches for.
        _test.Idp.Claims["email_verified"] = true;
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("http://localhost/", response.Headers.Location!.ToString());
        Assert.Equal(FakeIdp.ClientSecret, _test.Idp.LastTokenForm["client_secret"]);
        var user = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "alice", Ct));
        Assert.Equal("alice@example.test", user.Email);
        Assert.Equal(GroupLevels.User, user.GroupId);
        Assert.Equal("oidc", user.AuthSource);
        Assert.Null(user.PasswordHash);
        // Picture sync is on, so the claim URL is only downloaded (here it can't be), never stored as the picture.
        Assert.Null(user.Image);
        var link = await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct));
        Assert.Equal(("keycloak", FakeIdp.Issuer, "sub-alice", user.Id), (link.Provider, link.Issuer, link.Subject, link.UserId));
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AnyAsync(s => s.UserId == user.Id && !s.Revoked, Ct)));
        // The sign-in's entry names the session it started (the security alerts read its browser and network).
        var entry = await _test.WithDbAsync(db => db.AuditLog.SingleAsync(a => a.Action == "signin.oidc" && a.UserId == user.Id, Ct));
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AnyAsync(s => s.Id == entry.SessionId && s.UserId == user.Id, Ct)));

        var signIn = Assert.Single(_test.SignIns);
        Assert.Equal("oidc:keycloak", signIn.Method);
        Assert.Null(signIn.Password);
        Assert.False(signIn.ProviderTokens.ContainsKey("graph"));
        Assert.Equal("https://idp.test/alice.png", signIn.ProviderTokens["picture"]);
        Assert.DoesNotContain(_test.Logs.Entries, e => e.Message.Contains(FakeIdp.ClientSecret, StringComparison.Ordinal) || e.Message.Contains(FakeIdp.AccessToken, StringComparison.Ordinal));

        // The session is real: a signed-in user who isn't an admin is refused (403), not sent to sign in.
        using var admin = await client.GetAsync(new Uri("/admin", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);
    }

    [Fact]
    public async Task Without_picture_sync_a_new_account_starts_with_the_picture_claim_url()
    {
        await _test.ConfigureAsync();
        await _test.WithDbAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(AvatarSettings.Section, new AvatarSettings { Sync = false }, Ct);
            return true;
        });
        _test.Idp.Claims["picture"] = "https://idp.test/alice.png";
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("https://idp.test/alice.png", await _test.WithDbAsync(db => db.Users.Where(u => u.Username == "alice").Select(u => u.Image).SingleAsync(Ct)));
    }

    [Fact]
    public async Task Userinfo_claims_win_over_the_id_token_but_not_for_the_subject()
    {
        await _test.ConfigureAsync();
        _test.Idp.UserInfo = new() { ["sub"] = "sub-alice", ["preferred_username"] = "alice.userinfo", ["iss"] = "https://evil.test" };
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(await _test.WithDbAsync(db => db.Users.AnyAsync(u => u.Username == "alice.userinfo", Ct)));
        Assert.Equal(FakeIdp.Issuer, (await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct))).Issuer);
    }

    [Fact]
    public async Task A_token_signed_with_an_unknown_key_is_rejected()
    {
        await _test.ConfigureAsync();
        _test.Idp.SignWithWrongKey = true;

        var html = await FailedSignInAsync();

        Assert.Contains("signature is invalid", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_for_another_client_is_rejected()
    {
        await _test.ConfigureAsync();
        _test.Idp.Audience = "some-other-app";

        var html = await FailedSignInAsync();

        Assert.Contains("different client id", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_nonce_mismatch_is_rejected()
    {
        await _test.ConfigureAsync();
        _test.Idp.NonceOverride = "0123456789abcdef0123456789abcdef";

        var html = await FailedSignInAsync();

        Assert.Contains("Invalid nonce", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_state_is_single_use()
    {
        await _test.ConfigureAsync();
        using var client = _test.Client();
        var authorizeUrl = await OidcTestApp.StartAsync(client);
        var callback = new Uri($"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorizeUrl)}&state={QueryHelpers.ParseQuery(authorizeUrl.Query)["state"]}", UriKind.Relative);

        using (var first = await client.GetAsync(callback, Ct))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        using var again = await client.GetAsync(callback, Ct);
        Assert.Contains("already used", await again.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_replayed_state_cookie_is_refused_even_with_a_fresh_code()
    {
        await _test.ConfigureAsync();
        using var client = _test.App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        Uri authorizeUrl;
        string stateCookie;
        using (var start = await client.GetAsync(new Uri("/api/v2/oidc/keycloak/authorize", UriKind.Relative), Ct))
        {
            authorizeUrl = start.Headers.Location!;
            stateCookie = start.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(OidcPending.CookiePrefix, StringComparison.Ordinal)).Split(';')[0];
        }

        var state = QueryHelpers.ParseQuery(authorizeUrl.Query)["state"].ToString();
        using (var first = await CallbackAsync(_test.Idp.Approve(authorizeUrl)))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        // Someone who kept a copy of the cookie gets a new code for the same attempt and tries again.
        using var replay = await CallbackAsync(_test.Idp.Approve(authorizeUrl));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Contains("already used", await replay.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Single(_test.SignIns);

        async Task<HttpResponseMessage> CallbackAsync(string code)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/api/v2/oidc/keycloak/callback?code={code}&state={state}", UriKind.Relative));
            request.Headers.Add("Cookie", stateCookie);
            return await client.SendAsync(request, Ct);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sign_ins_started_in_two_tabs_both_finish(bool firstFirst)
    {
        await _test.ConfigureAsync();
        using var client = _test.Client();
        var (first, second) = (await OidcTestApp.StartAsync(client), await OidcTestApp.StartAsync(client));

        foreach (var authorizeUrl in firstFirst ? new[] { first, second } : [second, first])
        {
            using var back = await client.GetAsync(new Uri(
                $"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorizeUrl)}&state={QueryHelpers.ParseQuery(authorizeUrl.Query)["state"]}", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        }

        Assert.Equal(2, _test.SignIns.Count);
    }

    [Fact]
    public async Task A_made_up_answer_leaves_a_started_sign_in_alone()
    {
        await _test.ConfigureAsync();
        using var client = _test.Client();
        var authorizeUrl = await OidcTestApp.StartAsync(client);
        var state = QueryHelpers.ParseQuery(authorizeUrl.Query)["state"].ToString();

        foreach (var madeUp in new[] { new string('0', 31) + state[^1], "c" + new string('0', 31) + state[^1], "9", string.Empty })
        {
            using var refused = await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code=x&state={madeUp}", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        }

        using var back = await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorizeUrl)}&state={state}", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
    }

    [Fact]
    public async Task A_late_callback_is_told_it_took_too_long()
    {
        await _test.ConfigureAsync();
        using var client = _test.Client();
        var authorizeUrl = await OidcTestApp.StartAsync(client);
        var code = _test.Idp.Approve(authorizeUrl);
        _test.Time.Offset = TimeSpan.FromMinutes(11);

        using var late = await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={code}&state={QueryHelpers.ParseQuery(authorizeUrl.Query)["state"]}", UriKind.Relative), Ct);

        Assert.Contains("took longer than 10 minutes", await late.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Empty(_test.SignIns);
    }

    [Fact]
    public void Used_states_stay_refused_and_a_full_set_refuses_new_callbacks_until_entries_expire()
    {
        var time = new ShiftedTime();
        var used = new OidcConsumedStates(time, capacity: 100);
        var keepUntil = time.GetUtcNow() + OidcPending.Lifetime;

        Assert.Equal(StateUse.Consumed, used.TryConsume("first", keepUntil));
        Assert.Equal(StateUse.AlreadyUsed, used.TryConsume("first", keepUntil));
        for (var i = 0; i < 99; i++)
        {
            Assert.Equal(StateUse.Consumed, used.TryConsume($"flood-{i}", keepUntil));
        }

        // Full: nothing unexpired is forgotten, so the first state stays refused and new callbacks wait.
        Assert.Equal(StateUse.Full, used.TryConsume("one-too-many", keepUntil));
        Assert.Equal(StateUse.AlreadyUsed, used.TryConsume("first", keepUntil));
        Assert.Equal(100, used.Count);

        // Once their cookies can't be accepted any more, they're swept and there's room again.
        time.Offset = OidcPending.Lifetime + TimeSpan.FromMinutes(1);
        Assert.Equal(StateUse.Consumed, used.TryConsume("later", time.GetUtcNow() + OidcPending.Lifetime));
        Assert.Equal(1, used.Count);
    }

    [Fact]
    public void States_that_expire_out_of_order_are_swept_before_refusing_as_full()
    {
        var time = new ShiftedTime();
        var used = new OidcConsumedStates(time, capacity: 2);
        var now = time.GetUtcNow();

        // The first one lives longer than the second, so the oldest entry isn't the first to expire.
        Assert.Equal(StateUse.Consumed, used.TryConsume("long", now + TimeSpan.FromMinutes(10)));
        Assert.Equal(StateUse.Consumed, used.TryConsume("short", now + TimeSpan.FromMinutes(2)));
        Assert.Equal(StateUse.Full, used.TryConsume("third", now + TimeSpan.FromMinutes(10)));

        time.Offset = TimeSpan.FromMinutes(3);
        Assert.Equal(StateUse.Consumed, used.TryConsume("third", time.GetUtcNow() + TimeSpan.FromMinutes(10)));
        Assert.Equal(StateUse.AlreadyUsed, used.TryConsume("long", now + TimeSpan.FromMinutes(10)));
        Assert.Equal(2, used.Count);
    }

    [Fact]
    public async Task A_callback_is_refused_readably_while_too_many_sign_ins_are_remembered()
    {
        await _test.ConfigureAsync();
        var used = _test.App.Services.GetRequiredService<OidcConsumedStates>();
        var keepUntil = _test.Time.GetUtcNow() + OidcPending.Lifetime;
        for (var i = 0; used.TryConsume($"filler-{i}", keepUntil) == StateUse.Consumed; i++)
        {
        }

        var html = await FailedSignInAsync();

        Assert.Contains("Too many sign-ins are in progress", html, StringComparison.Ordinal);
        Assert.Empty(_test.SignIns);
    }
    [Fact]
    public async Task An_audience_that_only_differs_by_a_trailing_slash_is_rejected()
    {
        await _test.ConfigureAsync();
        _test.Idp.Audience = FakeIdp.ClientId + "/";

        var html = await FailedSignInAsync();

        Assert.Contains("different client id", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Provider_errors_are_explained()
    {
        await _test.ConfigureAsync();
        _test.Idp.TokenError = (HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"The secret is wrong."}""");
        var rejected = await FailedSignInAsync();

        await _test.ConfigureAsync("entra");
        using var client = _test.Client();
        var authorizeUrl = await OidcTestApp.StartAsync(client, "entra");
        var state = QueryHelpers.ParseQuery(authorizeUrl.Query)["state"].ToString();
        using var consent = await client.GetAsync(new Uri($"/api/v2/oidc/entra/callback?state={state}&error=invalid_client&error_description=AADSTS65001%3A+The+user+or+administrator+has+not+consented", UriKind.Relative), Ct);
        var consentHtml = await consent.Content.ReadAsStringAsync(Ct);

        // Without this browser's state the provider's text isn't repeated, so a crafted link can't put words on the page.
        using var other = _test.Client();
        using var crafted = await other.GetAsync(new Uri("/api/v2/oidc/keycloak/callback?error=x&error_description=Call+555-0100+for+help", UriKind.Relative), Ct);
        var craftedHtml = await crafted.Content.ReadAsStringAsync(Ct);

        Assert.Contains("client ID or secret", rejected, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        Assert.Contains("needs consent", consentHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("555-0100", craftedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void Entra_discovery_comes_from_the_tenant_unless_a_url_is_set()
    {
        var entra = OidcPresets.Find("entra")!;

        Assert.Equal(
            "https://login.microsoftonline.com/contoso.example/v2.0/.well-known/openid-configuration",
            entra.DiscoveryUrlFor(new OidcProviderSettings { TenantId = "contoso.example" }));
        Assert.Equal(
            "https://login.microsoftonline.com/contoso.example/v2.0/.well-known/openid-configuration?appid=205f153b-0000",
            entra.DiscoveryUrlFor(new OidcProviderSettings { TenantId = "contoso.example", ClientId = " 205f153b-0000 " }));
        Assert.Equal(FakeIdp.DiscoveryUrl, entra.DiscoveryUrlFor(new OidcProviderSettings { TenantId = "contoso.example", DiscoveryUrl = FakeIdp.DiscoveryUrl }));
        Assert.Null(entra.DiscoveryUrlFor(new OidcProviderSettings()));
    }

    [Fact]
    public async Task Entra_reads_groups_from_graph_on_overage_and_hands_the_access_token_to_hooks()
    {
        await _test.ConfigureAsync("entra", global: s => s.GroupMappings = new() { ["HomePort Power Users"] = GroupLevels.PowerUser });
        _test.Idp.Claims = new()
        {
            ["sub"] = "pairwise-sub",
            ["oid"] = "00000000-0000-0000-0000-0000000000a1",
            ["preferred_username"] = "dana@example.test",
            ["_claim_names"] = new Dictionary<string, string> { ["groups"] = "src1" },
        };
        _test.Idp.GraphGroups.Add(("11111111-0000-0000-0000-000000000001", "Everyone"));
        _test.Idp.GraphGroups.Add(("22222222-0000-0000-0000-000000000002", "HomePort Power Users"));
        _test.Idp.GraphPageSize = 1;
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client, "entra");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // Both pages, each as an advanced query: the group cast with $count=true and ConsistencyLevel: eventual.
        Assert.Equal(2, _test.Idp.GraphRequests.Count);
        Assert.All(_test.Idp.GraphRequests, request =>
        {
            Assert.Equal("/v1.0/me/transitiveMemberOf/microsoft.graph.group", request.Url.AbsolutePath);
            Assert.Contains("$count=true", request.Url.Query, StringComparison.Ordinal);
            Assert.Equal("eventual", request.ConsistencyLevel);
        });
        var user = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "dana@example.test", Ct));
        Assert.Equal(GroupLevels.PowerUser, user.GroupId);
        // No tenant id in the token, so Entra doesn't vouch for the address and the new account doesn't take it.
        Assert.Null(user.Email);
        Assert.Equal("00000000-0000-0000-0000-0000000000a1", (await _test.WithDbAsync(db => db.ExternalLogins.SingleAsync(Ct))).Subject);
        Assert.Equal(FakeIdp.AccessToken, Assert.Single(_test.SignIns).ProviderTokens["graph"]);
    }

    [Theory]
    [InlineData("failing page")]
    [InlineData("malformed page")]
    [InlineData("page limit")]
    public async Task Entra_refuses_to_sign_in_on_partial_group_membership(string problem)
    {
        await _test.ConfigureAsync("entra", global: s => s.GroupMappings = new() { ["Group 1"] = GroupLevels.PowerUser });
        _test.Idp.Claims = new() { ["sub"] = "s", ["oid"] = "o-dana", ["preferred_username"] = "dana@example.test", ["_claim_names"] = new Dictionary<string, string> { ["groups"] = "src1" } };
        _test.Idp.GraphPageSize = 1;
        for (var i = 0; i < (problem == "page limit" ? 11 : 3); i++)
        {
            _test.Idp.GraphGroups.Add(($"id-{i}", $"Group {i}"));
        }

        _test.Idp.GraphFailingPage = problem == "failing page" ? 1 : null;
        _test.Idp.GraphMalformedPage = problem == "malformed page" ? 2 : null;

        var html = await FailedSignInAsync("entra");

        Assert.Contains("couldn&#x27;t be read in full from Microsoft Graph", html, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Entra_using_only_the_id_token_refuses_an_overage_instead_of_asking_graph()
    {
        await _test.ConfigureAsync("entra", provider: p => p.IdTokenOnly = true, global: s => s.GroupMappings = new() { ["Group 1"] = GroupLevels.PowerUser });
        _test.Idp.Claims = new() { ["sub"] = "s", ["oid"] = "o-strict", ["preferred_username"] = "strict@example.test", ["_claim_names"] = new Dictionary<string, string> { ["groups"] = "src1" } };
        _test.Idp.GraphGroups.Add(("id-1", "Group 1"));

        var html = await FailedSignInAsync("entra");

        Assert.Contains("more groups than Microsoft can list", html, StringComparison.Ordinal);
        Assert.Empty(_test.Idp.GraphRequests);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Update_on_login_never_demotes_the_last_active_admin()
    {
        await _test.ConfigureAsync(provider: p =>
        {
            p.GroupMappings = new() { ["staff"] = GroupLevels.User };
            p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn;
        });
        var admin = await _test.AddUserAsync("alice", GroupLevels.Admin);
        await _test.AddUserAsync("disabled-admin", GroupLevels.Admin, change: u => u.Disabled = true);
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = admin.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        _test.Idp.Claims["groups"] = new[] { "staff" };
        using var client = _test.Client();

        using (var kept = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, kept.StatusCode);
        }

        Assert.Equal(GroupLevels.Admin, (await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == admin.Id, Ct))).GroupId);
        var audit = await _test.WithDbAsync(db => db.AuditLog.SingleAsync(a => a.Action == "oidc.lastAdminKept", Ct));
        Assert.Contains("last active Admin", audit.Detail, StringComparison.Ordinal);
        Assert.Contains(_test.Logs.Entries, e => e.Message.Contains("last active Admin", StringComparison.Ordinal));

        // With another active Admin the mapping applies.
        await _test.AddUserAsync("bob", GroupLevels.Admin);
        using (var demoted = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, demoted.StatusCode);
        }

        Assert.Equal(GroupLevels.User, (await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Id == admin.Id, Ct))).GroupId);
    }

    [Fact]
    public async Task Entra_signs_in_with_the_certificate_instead_of_a_secret()
    {
        await _test.ConfigureAsync("entra", provider: p => p.ClientAuth = OidcProviderSettings.AuthCertificate);
        _test.Idp.ExpectedCertificate = _test.App.Services.GetRequiredService<EntraCertificate>().Create();
        _test.Idp.Claims["oid"] = "00000000-0000-0000-0000-0000000000b2";
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client, "entra");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.False(_test.Idp.LastTokenForm.ContainsKey("client_secret"));
    }

    [Fact]
    public async Task With_the_certificate_a_secret_file_that_never_answers_holds_nothing_up()
    {
        var file = Path.Combine(_test.SecretFilesPath, "entra");
        await File.WriteAllTextAsync(file, "synthetic", Ct);
        await _test.ConfigureAsync("entra", provider: p => (p.ClientAuth, p.ClientSecretFile) = (OidcProviderSettings.AuthCertificate, "file:" + file));
        _test.Idp.ExpectedCertificate = _test.App.Services.GetRequiredService<EntraCertificate>().Create();
        _test.Idp.Claims["oid"] = "00000000-0000-0000-0000-0000000000b2";
        // As if an earlier read were still waiting for the file to open: every other one waits for the same.
        var opening = (ConcurrentDictionary<string, Task<SafeFileHandle>>)typeof(SecretFileHandle).GetField("Opening", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var path = _test.App.Services.GetRequiredService<SecretFileRule>().Find("file:" + file).Path!;
        Assert.True(opening.TryAdd(path, new TaskCompletionSource<SafeFileHandle>().Task));
        try
        {
            using var client = _test.Client();

            using var response = await _test.SignInAsync(client, "entra");

            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("http://localhost/", response.Headers.Location!.ToString());
            Assert.DoesNotContain(_test.Logs.Entries, e => e.Message.Contains(OidcProviderSettings.SecretName("entra"), StringComparison.Ordinal));
        }
        finally
        {
            opening.TryRemove(path, out _);
        }
    }

    [Fact]
    public async Task A_public_client_never_sends_the_stored_secret()
    {
        // A secret left over from when the client was confidential stays stored but isn't sent.
        await _test.ConfigureAsync(provider: p => p.ClientAuth = OidcProviderSettings.AuthNone);
        _test.Idp.PublicClient = true;
        using var client = _test.Client();

        using var response = await _test.SignInAsync(client);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("http://localhost/", response.Headers.Location!.ToString());
        Assert.False(_test.Idp.LastTokenForm.ContainsKey("client_secret"));
    }

    [Fact]
    public async Task Group_mappings_and_update_on_login_apply_to_linked_users()
    {
        await _test.ConfigureAsync(provider: p =>
        {
            p.GroupMappings = new() { ["Family"] = 5, ["Power"] = GroupLevels.PowerUser };
            p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn;
        });
        await _test.WithDbAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 5, Name = "Family" });
            return await db.SaveChangesAsync(Ct);
        });
        _test.Idp.Claims["groups"] = new[] { "/homeport/family", "corp\\power" };
        using var client = _test.Client();

        using (var first = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        Assert.Equal(5, (await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "alice", Ct))).GroupId);

        // Mode "first" took the first claim; the next sign-in with a different group updates it.
        _test.Idp.Claims["groups"] = new[] { "power@corp" };
        using var second = await _test.SignInAsync(client);
        var alice = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "alice", Ct));
        Assert.Equal(GroupLevels.PowerUser, alice.GroupId);

        // Both are in the audit log the way an admin's change would be, so the security alerts follow them in order.
        Assert.Equal($"User {alice.Id} 'alice' created at sign-in with keycloak; in group 5",
            (await _test.WithDbAsync(db => db.AuditLog.SingleAsync(a => a.Action == "user.create", Ct))).Detail);
        var moved = await _test.WithDbAsync(db => db.AuditLog.SingleAsync(a => a.Action == "user.update", Ct));
        Assert.Equal($"User {alice.Id} 'alice': group 5 to {GroupLevels.PowerUser}, from keycloak group mapping", moved.Detail);
        Assert.Null(moved.UserId);
    }

    [Theory]
    [InlineData(OidcSettings.ModeFirst, GroupLevels.PowerUser, GroupLevels.PowerUser, null)]
    [InlineData(OidcSettings.ModeHighest, GroupLevels.PowerUser, GroupLevels.PowerUser, null)]
    [InlineData(OidcSettings.ModeLowest, GroupLevels.PowerUser, GroupLevels.PowerUser, null)]
    public void A_held_mapping_is_skipped_but_takes_no_admin_rights(string mode, int? fresh, int? user, int? admin)
    {
        var mapped = MappedLevel.Of([(GroupLevels.Admin, true), (GroupLevels.PowerUser, false)], mode);

        Assert.Equal((fresh, user, admin), (mapped.Group, mapped.For(GroupLevels.User), mapped.For(GroupLevels.Admin)));
        // On its own it gives nothing, and never more than it would have given itself.
        Assert.Null(MappedLevel.Of([(GroupLevels.Admin, true)], mode).For(GroupLevels.User));
        Assert.Equal(GroupLevels.CoAdmin, MappedLevel.Of([(GroupLevels.CoAdmin, true), (GroupLevels.Admin, false)], OidcSettings.ModeFirst).Group);
        // Nor does anybody get less because another mapping decides meanwhile.
        Assert.Null(mapped.For(GroupLevels.CoAdmin));
        Assert.Null(MappedLevel.Of([(GroupLevels.CoAdmin, true)], mode).For(GroupLevels.Admin));
        Assert.Null(MappedLevel.Of([(GroupLevels.Admin, true), (GroupLevels.User, false)], mode).For(GroupLevels.PowerUser));
        // A Co-Admin whom it would have made an Admin stays a Co-Admin.
        Assert.Null(MappedLevel.Of([(GroupLevels.Admin, true), (GroupLevels.PowerUser, false)], OidcSettings.ModeHighest).For(GroupLevels.CoAdmin));
    }

    [Fact]
    public async Task A_held_mapping_gives_nothing_and_takes_nothing()
    {
        await _test.ConfigureAsync(provider: p =>
        {
            p.GroupMappings = new() { ["Ship/Keepers"] = GroupLevels.Admin, ["Keepers"] = GroupLevels.CoAdmin, ["Power"] = GroupLevels.PowerUser };
            p.HeldGroups = ["ship/keepers"];
            p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn;
            p.TwoFactor = OidcProviderSettings.TwoFactorNone;
        });
        using var client = _test.Client();
        async Task<int> LevelAfterAsync(params string[] groups)
        {
            _test.Idp.Claims["groups"] = groups;
            using var response = await _test.SignInAsync(client);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            return (await _test.WithDbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == "alice", Ct))).GroupId;
        }

        // A new account gets what the other groups give, and the held name isn't read as the shorter one.
        Assert.Equal(GroupLevels.PowerUser, await LevelAfterAsync("Ship/Keepers", "Power"));

        // Whoever is a Co-Admin or Admin already stays one, although their other group would give less.
        await _test.AddUserAsync("another-admin", GroupLevels.Admin);
        await _test.WithDbAsync(db => db.Users.Where(u => u.Username == "alice").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Ct));
        Assert.Equal(GroupLevels.CoAdmin, await LevelAfterAsync("Ship/Keepers", "Power"));

        Assert.Equal(GroupLevels.PowerUser, await LevelAfterAsync("Power"));
    }

    [Fact]
    public async Task A_mapping_that_makes_an_admin_drops_their_directory_password_copy_and_still_signs_them_in()
    {
        await _test.ConfigureAsync(provider: p =>
        {
            p.GroupMappings = new() { ["Family"] = 5, ["Keepers"] = GroupLevels.CoAdmin };
            p.UpdateGroupsOnLogin = OidcProviderSettings.UpdateOn;
            p.TwoFactor = OidcProviderSettings.TwoFactorNone;
        });
        await _test.WithDbAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 5, Name = "Family" });
            return await db.SaveChangesAsync(Ct);
        });
        _test.Idp.Claims["groups"] = new[] { "family" };
        using var client = _test.Client();
        using (var first = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        await _test.WithDbAsync(db => db.Users.Where(u => u.Username == "alice")
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, "copy").SetProperty(x => x.PasswordFromDirectory, true), Ct));
        var stamp = (await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "alice", Ct))).SecurityStamp;
        _test.Idp.Claims["groups"] = new[] { "keepers" };
        using var second = await _test.SignInAsync(client);

        var alice = await _test.WithDbAsync(db => db.Users.SingleAsync(u => u.Username == "alice", Ct));
        Assert.Equal((GroupLevels.CoAdmin, null), (alice.GroupId, alice.PasswordHash));
        // Pending password sign-ins under the old stamp end; this sign-in goes on.
        Assert.NotEqual(stamp, alice.SecurityStamp);
        Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AnyAsync(s => s.UserId == alice.Id && !s.Revoked, Ct)));
    }

    [Fact]
    public async Task Admins_are_never_linked_automatically()
    {
        await _test.ConfigureAsync();
        await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");

        var html = await FailedSignInAsync();

        Assert.Contains("admin account is never linked", html, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
    }

    [Fact]
    public async Task A_provider_allowed_to_links_an_admin_that_already_uses_single_sign_on()
    {
        await _test.ConfigureAsync(provider: p => p.LinkAdmins = true);
        var alice = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "synology", Issuer = "https://dsm.example.test", Subject = "alice", UserId = alice.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        using var client = _test.Client();

        using var first = await _test.SignInAsync(client);

        Assert.Equal(alice.Id, Assert.Single(_test.SignIns).User.Id);
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "oidc.link" && a.UserId == alice.Id, Ct)));
    }

    [Fact]
    public async Task A_refused_second_step_leaves_no_admin_link()
    {
        await _test.ConfigureAsync(provider: p =>
        {
            p.LinkAdmins = true;
            p.TwoFactor = OidcProviderSettings.TwoFactorAdmins;
        });
        await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");

        await FailedSignInAsync();

        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(Ct)));
    }

    [Fact]
    public async Task After_the_first_link_only_the_subject_counts()
    {
        await _test.ConfigureAsync();
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        var carol = await _test.AddUserAsync("carol", GroupLevels.User, "carol@example.test");
        using var client = _test.Client();
        using (var first = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        }

        // Alice is renamed to carol at the provider, email and all: she still signs in as alice.
        _test.Idp.Claims = FakeIdp.Person("sub-alice", "carol", "carol@example.test");
        using (var renamed = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, renamed.StatusCode);
        }

        Assert.Equal([alice.Id, alice.Id], _test.SignIns.Select(s => s.User.Id));
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.UserId == carol.Id, Ct)));

        // Someone else at the provider calling themselves alice can't take over the linked account.
        _test.Idp.Claims = FakeIdp.Person("sub-mallory", "alice", "alice@example.test");
        var html = await FailedSignInAsync();
        Assert.Contains("already uses single sign-on", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Links_by_email_only_when_allowed()
    {
        await _test.ConfigureAsync(global: s => s.LinkExistingUsers = false);
        var existing = await _test.AddUserAsync("alice.local", GroupLevels.User, "alice@example.test");
        _test.Idp.Claims["email_verified"] = true;
        using var client = _test.Client();

        using (var off = await _test.SignInAsync(client))
        {
            Assert.Equal(HttpStatusCode.Redirect, off.StatusCode);
            Assert.NotEqual(existing.Id, Assert.Single(_test.SignIns).User.Id);
        }

        await _test.ConfigureAsync(global: s => s.LinkExistingUsers = true);
        _test.Idp.Claims = FakeIdp.Person("sub-alice-2", "alice.sso", "alice@example.test");
        _test.Idp.Claims["email_verified"] = true;
        using var on = await _test.SignInAsync(client);
        Assert.Equal(HttpStatusCode.Redirect, on.StatusCode);
        Assert.Equal(existing.Id, _test.SignIns[^1].User.Id);
    }

    [Fact]
    public async Task Only_the_first_single_sign_on_link_is_made_automatically()
    {
        await _test.ConfigureAsync();
        var alice = await _test.AddUserAsync("alice", GroupLevels.User, "alice@example.test");
        // A directory link from LDAP sign-in isn't single sign-on and doesn't count.
        await _test.WithDbAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "ldap", Issuer = "ldap://dc.example.test", Subject = "S-1-5-21-1", UserId = alice.Id, Linked = DateTime.UtcNow });
            return await db.SaveChangesAsync(Ct);
        });
        using var client = _test.Client();
        using (var first = await _test.SignInAsync(client))
        {
            Assert.Equal(alice.Id, Assert.Single(_test.SignIns).User.Id);
        }

        // Synology names the same person alice too, but the account already has its first link: no second one automatically.
        await _test.ConfigureAsync("synology");
        _test.Idp.Claims = new() { ["sub"] = "syno-alice", ["username"] = "alice" };
        var html = await FailedSignInAsync("synology");

        Assert.Contains("already uses single sign-on", html, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.ExternalLogins.AnyAsync(l => l.Provider == "synology", Ct)));
    }

    [Fact]
    public async Task Without_auto_create_an_unknown_person_is_refused()
    {
        await _test.ConfigureAsync(global: s => s.AutoCreateUsers = false);

        var html = await FailedSignInAsync();

        Assert.Contains("Failed to create or link user", html, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Users.AnyAsync(Ct)));
    }

    [Fact]
    public async Task Locked_and_disabled_accounts_are_refused()
    {
        await _test.ConfigureAsync();
        await _test.AddUserAsync("alice", GroupLevels.User, change: u => u.Disabled = true);
        await _test.AddUserAsync("bob", GroupLevels.User, change: u => u.Locked = true);

        var disabled = await FailedSignInAsync();
        _test.Idp.Claims = FakeIdp.Person("sub-bob", "bob", null);
        var locked = await FailedSignInAsync();

        Assert.Contains("disabled", disabled, StringComparison.Ordinal);
        Assert.Contains("locked", locked, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
    }

    /// <summary>Signs in expecting Organizr's failure page: HTML with status 200 and no session.</summary>
    private async Task<string> FailedSignInAsync(string providerId = "keycloak")
    {
        using var client = _test.Client();
        using var response = await _test.SignInAsync(client, providerId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith("homeport_session=", StringComparison.Ordinal)));
        return await response.Content.ReadAsStringAsync(Ct);
    }
}
