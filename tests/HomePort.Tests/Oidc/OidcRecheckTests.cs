using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>The periodic <c>prompt=none</c> re-check of single sign-on sessions.</summary>
public sealed class OidcRecheckTests : IDisposable
{
    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData(0, 1000, false)]
    [InlineData(4, 3.9, false)]
    [InlineData(4, 4, true)]
    [InlineData(4, 30, true)]
    // The clock ran ahead and was put right: due now. A few minutes are only the clock being set.
    [InlineData(4, -1, true)]
    [InlineData(4, -0.05, false)]
    [InlineData(0, -1, false)]
    public void A_session_is_due_after_the_set_hours(int hours, double hoursSince, bool due)
    {
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(due, OidcRecheck.IsDue(now.AddHours(-hoursSince), hours, now));
    }

    [Fact]
    public void A_try_noted_ahead_does_not_hold_up_the_next_one()
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var attempts = new OidcRecheckAttempts();

        Assert.True(attempts.TryStart("one", now.AddDays(1)));
        Assert.True(attempts.TryStart("one", now));
        Assert.False(attempts.TryStart("one", now.AddMinutes(14)));
        Assert.True(attempts.TryStart("one", now.AddMinutes(15)));
    }

    [Fact]
    public async Task Before_the_hours_are_up_nothing_happens()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(3);

        using var page = await NavigateAsync(client, "/account/security");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [Fact]
    public async Task Switched_off_it_never_happens()
    {
        using var client = await SignedInAsync(recheckHours: 0);
        _test.Time.Offset = TimeSpan.FromDays(3);

        using var page = await NavigateAsync(client, "/account/security");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [Fact]
    public async Task Api_calls_and_fetches_never_start_it()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        using var fetch = await NavigateAsync(client, "/account/security", mode: "cors", destination: "empty");
        using var json = await client.GetAsync(new Uri("/api/v2/oidc/providers", UriKind.Relative), Ct);
        using var xhr = await NavigateAsync(client, "/account/security", xhr: true);

        Assert.Equal(HttpStatusCode.OK, fetch.StatusCode);
        Assert.NotEqual(HttpStatusCode.Redirect, json.StatusCode);
        Assert.Equal(HttpStatusCode.OK, xhr.StatusCode);
    }

    [Fact]
    public async Task When_the_provider_still_knows_the_person_the_session_goes_on_with_fresh_groups()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        Assert.Equal(GroupLevels.PowerUser, await GroupAsync());
        _test.Time.Offset = TimeSpan.FromHours(5);
        var authTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var authorize = await StartRecheckAsync(client, "/account/security?tab=1");
        _test.Idp.Claims["groups"] = new[] { "Staff" };
        _test.Idp.Claims["auth_time"] = authTime;
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        Assert.Equal("/account/security?tab=1", back.Headers.Location!.OriginalString);
        var session = await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct));
        Assert.False(session.Revoked);
        Assert.Equal(_test.Time.GetUtcNow().UtcDateTime, session.ProviderCheckedAt!.Value, TimeSpan.FromMinutes(1));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(authTime).UtcDateTime, session.AuthTime);
        Assert.Equal(GroupLevels.User, await GroupAsync());
        using var page = await NavigateAsync(client, "/account/security");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
    }

    [Fact]
    public async Task A_recheck_without_a_second_step_doesnt_renew_it()
    {
        _test.Idp.Claims["amr"] = new[] { "pwd", "mfa" };
        var signedInAt = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds();
        _test.Idp.Claims["auth_time"] = signedInAt;
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        var session = await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct));
        Assert.False(session.Revoked);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(signedInAt).UtcDateTime, session.AuthTime);
    }

    [Fact]
    public async Task A_recheck_that_says_the_password_never_expires_drops_the_date()
    {
        _test.Idp.Claims["ship_pwd_expires_at"] = DateTimeOffset.UtcNow.AddDays(3).ToString("O");
        using var client = await SignedInAsync(recheckHours: 4);
        Assert.NotNull((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).PasswordExpires);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims["ship_pwd_expires_at"] = "never";
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        Assert.Null((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).PasswordExpires);
    }

    [Theory]
    [InlineData("login_required")]
    [InlineData("interaction_required")]
    [InlineData("consent_required")]
    public async Task When_the_provider_wants_a_new_sign_in_the_session_ends(string error)
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        using var back = await CallbackAsync(client, authorize, $"error={error}");

        Assert.Equal($"{AuthSetup.SignInPath}?ended={OidcRecheck.EndedNote}&{AuthSetup.ReturnUrlParameter}=%2Faccount%2Fsecurity", back.Headers.Location!.OriginalString);
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AllAsync(s => s.Revoked, Ct)));
        Assert.True(await _test.WithDbAsync(db => db.AuditLog.AnyAsync(a => a.Action == "signout.oidc-recheck", Ct)));
        var signIn = await client.GetStringAsync(back.Headers.Location, Ct);
        Assert.Contains(OidcRecheck.EndedText, signIn, StringComparison.Ordinal);
    }

    /// <summary>Once it's decided, ending the session doesn't depend on the request that found out.</summary>
    [Theory]
    [InlineData("before the entry")]
    [InlineData("right after it")]
    public async Task The_session_ends_also_when_the_request_is_gone(string when)
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);
        var authorize = await StartRecheckAsync(client, "/account/security");
        using var request = new CancellationTokenSource();
        async Task GoAsync()
        {
            await request.CancelAsync();
            // Until the server has noticed.
            await Task.Delay(200, Ct);
        }

        if (when == "before the entry")
        {
            _test.Writes.Before = GoAsync;
        }
        else
        {
            _test.App.Services.GetRequiredService<SignInHooks>().OnSigningOut((_, _, _) => GoAsync());
        }

        var state = QueryHelpers.ParseQuery(authorize.Query)["state"];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?error=login_required&state={state}", UriKind.Relative), request.Token));

        // The server goes on by itself.
        for (var tries = 0; tries < 50 && !await EndedAsync(); tries++)
        {
            await Task.Delay(100, Ct);
        }

        Assert.True(await EndedAsync());
        Assert.Equal(1, await _test.WithDbAsync(db => db.AuditLog.CountAsync(a => a.Action == "signout.oidc-recheck", Ct)));

        Task<bool> EndedAsync() => _test.WithDbAsync(db => db.Sessions.AllAsync(s => s.Revoked, Ct));
    }

    /// <summary>An answer from before the provider changed says nothing about them: it asks again a little later.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_connection_changed_meanwhile_it_is_asked_again(bool refused)
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);
        var authorize = await StartRecheckAsync(client, "/account/security");
        await _test.WithDbAsync(async db =>
        {
            var store = new SettingsStore(db, _test.Time);
            var provider = await store.GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("keycloak"), Ct);
            provider.ConnectionChanged = _test.Time.GetUtcNow().UtcDateTime;
            await store.SaveAsync(OidcProviderSettings.SectionFor("keycloak"), provider, Ct);
            return provider;
        });

        using var back = await CallbackAsync(client, authorize, refused ? "error=login_required" : $"code={_test.Idp.Approve(authorize)}");

        Assert.Equal("/account/security", back.Headers.Location!.OriginalString);
        Assert.False((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).Revoked);
        _test.Time.Offset += OidcRecheck.RetryAfter;
        await StartRecheckAsync(client, "/account/security");
    }

    [Fact]
    public async Task When_a_different_person_comes_back_the_session_ends()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims = FakeIdp.Person("sub-mallory", "mallory", "mallory@example.test");
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        Assert.StartsWith($"{AuthSetup.SignInPath}?ended={OidcRecheck.EndedNote}", back.Headers.Location!.OriginalString, StringComparison.Ordinal);
        Assert.True(await _test.WithDbAsync(db => db.Sessions.AllAsync(s => s.Revoked, Ct)));
    }

    [Fact]
    public async Task While_the_provider_is_having_trouble_the_session_goes_on_and_is_checked_later()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        using var back = await CallbackAsync(client, authorize, "error=temporarily_unavailable");
        using var soon = await NavigateAsync(client, "/account/security");
        _test.Time.Offset += OidcRecheck.RetryAfter;
        using var later = await NavigateAsync(client, "/account/security");

        Assert.Equal("/account/security", back.Headers.Location!.OriginalString);
        Assert.False((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).Revoked);
        Assert.Equal(HttpStatusCode.OK, soon.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, later.StatusCode);
        Assert.StartsWith(FakeIdp.Issuer + "/authorize?", later.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"error":"temporarily_unavailable"}""")]
    [InlineData(HttpStatusCode.InternalServerError, "<html>oops</html>")]
    [InlineData(HttpStatusCode.OK, "<html>Down for maintenance</html>")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":"slow_down"}""")]
    [InlineData(HttpStatusCode.InternalServerError, """{"error":"invalid_grant"}""")]
    // No verdict in it.
    [InlineData(HttpStatusCode.BadRequest, "{}")]
    [InlineData(HttpStatusCode.BadRequest, "")]
    [InlineData(HttpStatusCode.BadRequest, "null")]
    [InlineData(HttpStatusCode.BadRequest, "[]")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":400}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"invalid_grant"}}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":""}""")]
    [InlineData(HttpStatusCode.NotFound, "<html>No such page</html>")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task A_token_endpoint_in_trouble_keeps_the_session(HttpStatusCode status, string body)
    {
        using var client = await SignedInAsync(recheckHours: 4);
        var before = await _test.WithDbAsync(db => db.Sessions.AsNoTracking().SingleAsync(Ct));
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.TokenError = (status, body);
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");
        _test.Time.Offset += OidcRecheck.RetryAfter;
        using var later = await NavigateAsync(client, "/account/security");

        Assert.Equal("/account/security", back.Headers.Location!.OriginalString);
        // It goes on as when the provider can't be reached: asked again soon, and not a minute longer than it had.
        var after = await _test.WithDbAsync(db => db.Sessions.AsNoTracking().SingleAsync(Ct));
        Assert.False(after.Revoked);
        Assert.Equal((before.ProviderCheckedAt, before.Expires), (after.ProviderCheckedAt, after.Expires));
        Assert.Equal(HttpStatusCode.Redirect, later.StatusCode);
    }

    [Fact]
    public async Task What_the_provider_said_about_a_refused_re_check_is_kept()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.TokenError = (HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"The account\r\nwas moved."}""");
        (await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}")).Dispose();

        var detail = await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == "signout.oidc-recheck").Select(a => a.Detail).SingleAsync(Ct));
        Assert.Contains("(the provider answered invalid_grant: The account was moved.)", detail, StringComparison.Ordinal);
        Assert.Contains(_test.Logs.Entries, entry => entry.Message.Contains("The account was moved.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Newly_mapped_to_a_group_that_needs_a_second_step_the_answer_must_prove_one(bool proves)
    {
        using var client = await SignedInAsync(recheckHours: 4, provider: p => p.TwoFactor = OidcProviderSettings.TwoFactorAdmins);
        await _test.AddUserAsync("other-admin", GroupLevels.Admin);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims["groups"] = new[] { "Admins" };
        _test.Idp.Claims["amr"] = proves ? new[] { "pwd", "otp" } : new[] { "pwd" };
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        var session = await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct));
        Assert.Equal(!proves, session.Revoked);
        Assert.Equal(proves ? GroupLevels.Admin : GroupLevels.PowerUser, await GroupAsync());
        Assert.Equal(proves ? OidcAssurance.ByProvider : null, session.SecondFactor);
    }

    [Fact]
    public async Task The_last_admin_kept_admin_by_the_mapping_still_needs_the_second_step()
    {
        using var client = await SignedInAsync(recheckHours: 4, provider: p => p.TwoFactor = OidcProviderSettings.TwoFactorAdmins);
        await _test.WithDbAsync(db => db.Users.Where(u => u.Username == "alice").ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin), Ct));
        _test.Time.Offset = TimeSpan.FromHours(5);

        // Mapped to Users now, but as the only Admin she stays Admin, so the Admins' rule applies.
        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims["groups"] = new[] { "Staff" };
        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        Assert.True((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).Revoked);
        Assert.Equal(GroupLevels.Admin, await GroupAsync());
    }

    [Fact]
    public async Task A_session_signed_out_while_the_provider_answers_doesnt_apply_the_mapping()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims["groups"] = new[] { "Admins" };
        _test.Idp.BeforeToken = () => _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Ct));
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        Assert.Equal(GroupLevels.PowerUser, await GroupAsync());
    }

    [Fact]
    public async Task A_new_sid_the_provider_already_logged_out_ends_the_session()
    {
        using var client = await SignedInAsync(recheckHours: 4);
        _test.Time.Offset = TimeSpan.FromHours(5);

        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims["sid"] = "sid-new";
        _test.App.Services.GetRequiredService<OidcRecentLogouts>().Note("keycloak", "sid-new", signed: true);
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        Assert.True((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).Revoked);
    }

    [Fact]
    public async Task A_provider_proof_stops_counting_once_the_provider_is_no_longer_trusted()
    {
        _test.Idp.Claims["amr"] = new[] { "mfa" };
        using var client = await SignedInAsync(recheckHours: 4, provider: p => p.TwoFactor = OidcProviderSettings.TwoFactorAdmins);
        Assert.Equal(OidcAssurance.ByProvider, (await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).SecondFactor);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var section = OidcProviderSettings.SectionFor("keycloak");
            var provider = await store.GetAsync<OidcProviderSettings>(section, Ct);
            provider.TrustProviderTwoFactor = false;
            await store.SaveAsync(section, provider, Ct);
        }

        _test.Time.Offset = TimeSpan.FromHours(5);
        var authorize = await StartRecheckAsync(client, "/account/security");
        _test.Idp.Claims["groups"] = new[] { "Admins" };
        using var back = await CallbackAsync(client, authorize, $"code={_test.Idp.Approve(authorize)}");

        Assert.True((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).Revoked);
    }

    // Alice signs in, mapped into Power Users by her Owners group, with group updates at sign-in on.
    private async Task<HttpClient> SignedInAsync(int recheckHours, Action<OidcProviderSettings>? provider = null)
    {
        _test.Idp.Claims["groups"] = new[] { "Owners" };
        await _test.ConfigureAsync(
            global: g =>
            {
                g.GroupMappings = new() { ["Owners"] = GroupLevels.PowerUser, ["Staff"] = GroupLevels.User, ["Admins"] = GroupLevels.Admin };
                g.UpdateGroupsOnLogin = true;
            },
            provider: p =>
            {
                p.RecheckHours = recheckHours;
                provider?.Invoke(p);
            });
        var client = _test.Client();
        using var response = await _test.SignInAsync(client);
        Assert.Equal("http://localhost/", response.Headers.Location!.ToString());
        return client;
    }

    private static async Task<Uri> StartRecheckAsync(HttpClient client, string path)
    {
        using var page = await NavigateAsync(client, path);
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        var authorize = page.Headers.Location!;
        Assert.StartsWith(FakeIdp.Issuer + "/authorize?", authorize.ToString(), StringComparison.Ordinal);
        Assert.Equal("none", QueryHelpers.ParseQuery(authorize.Query)["prompt"].ToString());
        return authorize;
    }

    private static Task<HttpResponseMessage> CallbackAsync(HttpClient client, Uri authorize, string answer)
    {
        var state = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
        return client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?{answer}&state={state}", UriKind.Relative), Ct);
    }

    private static Task<HttpResponseMessage> NavigateAsync(HttpClient client, string path, string mode = "navigate", string destination = "document", bool xhr = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
        request.Headers.Add("Sec-Fetch-Mode", mode);
        request.Headers.Add("Sec-Fetch-Dest", destination);
        if (xhr)
        {
            request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        }

        return client.SendAsync(request, Ct);
    }

    private Task<int> GroupAsync() => _test.WithDbAsync(db => db.Users.Where(u => u.Username == "alice").Select(u => u.GroupId).SingleAsync(Ct));
}
