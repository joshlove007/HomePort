using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Confirming sensitive actions: a single sign-on second step in place of a HomePort code, and its settings.</summary>
public sealed class StepUpTests : IDisposable
{
    private const string Totp32 = "JBSWY3DPEHPK3PXP";

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task A_providers_second_step_counts_for_its_window_and_no_longer()
    {
        var (user, _) = await SignedInAsync("pwd", "mfa");

        Assert.Equal(FreshCodeResult.Ok, await CheckAsync(user));
        _test.Time.Offset = TimeSpan.FromMinutes(59);
        Assert.Equal(FreshCodeResult.Ok, await CheckAsync(user));
        _test.Time.Offset = TimeSpan.FromMinutes(61);
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
        await SaveSettingsAsync(new StepUpSettings { SsoMinutes = StepUpSettings.WholeSession });
        Assert.Equal(FreshCodeResult.Ok, await CheckAsync(user));
    }

    [Fact]
    public async Task The_window_counts_from_auth_time_when_the_provider_reports_it()
    {
        _test.Idp.Claims["auth_time"] = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        var (user, _) = await SignedInAsync("pwd", "mfa");

        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
    }

    [Fact]
    public async Task It_counts_only_for_that_persons_proved_live_session_at_a_trusted_enabled_provider()
    {
        var (user, session) = await SignedInAsync("pwd", "mfa");
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);

        // Someone else's session, no session, a token.
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(other, sessionId: session));
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user, sessionId: "none"));
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user, via: AdminVia.Token(1, "agent")));

        await SaveSettingsAsync(new StepUpSettings { AcceptSso = false });
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
        await SaveSettingsAsync(new StepUpSettings());

        await ReconfigureAsync(p => p.TrustProviderTwoFactor = false);
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
        await ReconfigureAsync(p => p.Enabled = false);
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
        await ReconfigureAsync();
        Assert.Equal(FreshCodeResult.Ok, await CheckAsync(user));

        // Settings saved since the session began: it could have been pointed anywhere.
        await _test.ConfigureAsync();
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
        await AgeSettingsAsync();

        // An identity linked after the session began, or a session whose second step nobody checked.
        await UpdateAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddHours(1)), Ct));
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
        await UpdateAsync(db => db.ExternalLogins.ExecuteUpdateAsync(l => l.SetProperty(x => x.Linked, DateTime.UtcNow.AddDays(-1)), Ct));
        await UpdateAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.SecondFactor, (string?)null), Ct));
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
    }

    [Fact]
    public async Task Someone_with_no_HomePort_code_turns_on_apply_without_approval_with_their_providers_second_step()
    {
        var (user, session) = await SignedInAsync("pwd", "totp", "mfa");
        var token = new ApiToken
        {
            Name = "Rigging for alice",
            Kind = ApiToken.KindService,
            OwnerScope = "rigging",
            TokenHash = ApiToken.HashOf("synthetic"),
            Scopes = "config:plan",
            UserId = user.Id,
            Created = DateTime.UtcNow,
            Expires = DateTime.UtcNow.AddDays(1),
        };
        await UpdateAsync(async db =>
        {
            db.ApiTokens.Add(token);
            return await db.SaveChangesAsync(Ct);
        });

        await using var scope = _test.App.Services.CreateAsyncScope();
        var error = await ApiTokenTrust.SetAsync(AdminCall.ForPage(scope.ServiceProvider, Caller(user, session)), token.Id, true, null, Ct);

        Assert.Null(error);
        Assert.NotNull((await _test.WithDbAsync(db => db.ApiTokens.AsNoTracking().SingleAsync(Ct))).TrustedSince);
    }

    [Fact]
    public async Task Asking_for_less_needs_confirming_and_is_recorded()
    {
        var admin = await _test.AddUserAsync("alex", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        var session = await SessionAsync();
        var off = new StepUpSettings { Required = false };

        Assert.Equal("stepup.needs-2fa", (await SaveAsync(admin, session, off, null))?.Code);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), Totp32, Ct);
        }

        Assert.Equal("stepup.code", (await SaveAsync(admin, session, off, null))?.Code);
        Assert.Equal("stepup.code", (await SaveAsync(admin, session, new StepUpSettings { SsoMinutes = 720 }, null))?.Code);

        // Asking for more needs nothing.
        Assert.Null(await SaveAsync(admin, session, new StepUpSettings { AcceptSso = false, SsoMinutes = 15 }, null));
        Assert.Equal("stepup.code", (await SaveAsync(admin, session, new StepUpSettings { SsoMinutes = 15 }, null))?.Code);
        Assert.Null(await SaveAsync(admin, session, off, Code()));

        Assert.Equal(FreshCodeResult.Ok, await CheckAsync(admin, sessionId: session));
        Assert.Equal([StepUpAdmin.UpdateAction, StepUpAdmin.WeakenAction], await _test.WithDbAsync(db => db.AuditLog
            .Where(a => a.Action.StartsWith("stepup.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Ct)));
        Assert.Equal("stepup.forbidden", (await SaveAsync(await _test.AddUserAsync("co", GroupLevels.CoAdmin), session, new StepUpSettings(), null))?.Code);
    }

    [Fact]
    public async Task Confirming_at_the_provider_again_renews_this_session_only()
    {
        var (user, session) = await SignedInAsync("pwd", "mfa");
        _test.Time.Offset = TimeSpan.FromHours(2);
        var client = _client!;

        var authorize = await StartConfirmAsync(client);
        var query = QueryHelpers.ParseQuery(authorize.Query);
        Assert.Equal("login", query["prompt"]);
        Assert.Equal("0", query["max_age"]);
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        using var back = await CallbackAsync(client, authorize);

        Assert.Equal("/admin/plans/pl_1", back.Headers.Location!.OriginalString);
        Assert.Equal(FreshCodeResult.Ok, await CheckAsync(user));
        var row = Assert.Single(await _test.WithDbAsync(db => db.Sessions.ToListAsync(Ct)));
        Assert.Equal((session, "keycloak"), (row.Id, row.ConfirmedProvider));
    }

    [Theory]
    [InlineData("account")]
    [InlineData("mfa")]
    [InlineData("stale")]
    public async Task A_confirmation_that_proves_too_little_changes_nothing(string outcome)
    {
        var (user, _) = await SignedInAsync("pwd", "mfa");
        _test.Time.Offset = TimeSpan.FromHours(2);
        _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().ToUnixTimeSeconds();
        switch (outcome)
        {
            case "account":
                _test.Idp.Claims["sub"] = "sub-mallory";
                break;
            case "mfa":
                _test.Idp.Claims["amr"] = new[] { "pwd" };
                break;
            default:
                _test.Idp.Claims["auth_time"] = _test.Time.GetUtcNow().AddHours(-1).ToUnixTimeSeconds();
                break;
        }

        using var back = await CallbackAsync(_client!, await StartConfirmAsync(_client!));

        Assert.Equal("/admin/plans/pl_1?confirm=" + outcome, back.Headers.Location!.OriginalString);
        Assert.Null((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).ConfirmedAt);
        Assert.Equal(FreshCodeResult.NoTwoFactor, await CheckAsync(user));
    }

    [Fact]
    public async Task Auth_time_is_asked_for_but_not_required()
    {
        await SignedInAsync("pwd", "mfa");
        Assert.False(QueryHelpers.ParseQuery((await StartConfirmAsync(_client!)).Query).ContainsKey("claims"));

        await using var scope = _test.App.Services.CreateAsyncScope();
        _test.Idp.Discovery["claims_parameter_supported"] = true;
        await scope.ServiceProvider.GetRequiredService<OidcHttp>().GetDiscoveryAsync(FakeIdp.DiscoveryUrl, fresh: true, Ct);
        var authorize = await StartConfirmAsync(_client!);
        Assert.Equal("""{"id_token":{"auth_time":null}}""", QueryHelpers.ParseQuery(authorize.Query)["claims"]);

        _test.Idp.Claims.Remove("auth_time");
        using var back = await CallbackAsync(_client!, authorize);

        Assert.Equal("/admin/plans/pl_1", back.Headers.Location!.OriginalString);
        Assert.NotNull((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).ConfirmedAt);
        Assert.Contains("didn't say when", await _test.WithDbAsync(db => db.AuditLog.Where(a => a.Action == OidcConfirm.AuditAction).Select(a => a.Detail).SingleAsync(Ct)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_confirmation_that_took_too_long_goes_back_to_the_page_and_changes_nothing()
    {
        await SignedInAsync("pwd", "mfa");
        var authorize = await StartConfirmAsync(_client!);
        _test.Time.Offset = TimeSpan.FromMinutes(11);

        using var back = await CallbackAsync(_client!, authorize);

        Assert.Equal("/admin/plans/pl_1?confirm=expired", back.Headers.Location!.OriginalString);
        Assert.Null((await _test.WithDbAsync(db => db.Sessions.SingleAsync(Ct))).ConfirmedAt);
    }

    [Fact]
    public async Task A_confirmation_in_a_new_tab_ends_on_a_page_that_says_how_it_went()
    {
        await SignedInAsync("pwd", "mfa");

        using var done = await CallbackAsync(_client!, await StartConfirmAsync(_client!, OidcConfirm.DonePath));
        Assert.Equal("/oidc/confirmed?confirm=ok", done.Headers.Location!.OriginalString);
        var page = await _client!.GetStringAsync(done.Headers.Location, Ct);
        Assert.Contains("Close this tab and carry on", page, StringComparison.Ordinal);
        Assert.Contains("/js/confirm-done.js\" data-result=\"ok\"", page, StringComparison.Ordinal);

        _test.Idp.Claims["amr"] = new[] { "pwd" };
        using var refused = await CallbackAsync(_client!, await StartConfirmAsync(_client!, OidcConfirm.DonePath));
        Assert.Equal("/oidc/confirmed?confirm=mfa", refused.Headers.Location!.OriginalString);
        Assert.Contains("confirm a second step", await _client!.GetStringAsync(refused.Headers.Location, Ct), StringComparison.Ordinal);

        // Opened by hand, or with a word it doesn't know, it never says it worked, and shows only its own words.
        foreach (var address in new[] { "/oidc/confirmed", "/oidc/confirmed?confirm=%22%3E%3Cb%3Eno" })
        {
            var other = await _client!.GetStringAsync(new Uri(address, UriKind.Relative), Ct);
            Assert.Contains("work. Try again.", other, StringComparison.Ordinal);
            Assert.DoesNotContain("<b>no", other, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_confirmation_started_by_another_session_is_ignored()
    {
        await SignedInAsync("pwd", "mfa");
        var authorize = await StartConfirmAsync(_client!);
        var other = await _test.AddUserAsync("bob", GroupLevels.Admin);
        using (var switched = await _client!.GetAsync(new Uri($"/test/signin?user={other.Id}", UriKind.Relative), Ct))
        {
            switched.EnsureSuccessStatusCode();
        }

        using var back = await CallbackAsync(_client, authorize);

        Assert.Equal("/admin/plans/pl_1", back.Headers.Location!.OriginalString);
        Assert.DoesNotContain(await _test.WithDbAsync(db => db.Sessions.ToListAsync(Ct)), s => s.ConfirmedAt is not null);
    }

    private HttpClient? _client;

    // An Admin with the identity linked a day ago, signed in through the provider with these amr values.
    private async Task<(User User, string Session)> SignedInAsync(params string[] amr)
    {
        await _test.ConfigureAsync();
        var user = await _test.AddUserAsync("alice", GroupLevels.Admin, "alice@example.test");
        await UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-1) });
            return await db.SaveChangesAsync(Ct);
        });
        _test.Idp.Claims["amr"] = amr;
        _client = _test.Client();
        using var signedIn = await _test.SignInAsync(_client);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        return (user, await SessionAsync());
    }

    private Task<string> SessionAsync() => _test.WithDbAsync(db => db.Sessions.Select(s => s.Id).SingleAsync(Ct));

    private static CurrentUser Caller(User user, string? session) => new(user.Id, user.Username, user.GroupId, session);

    private async Task<FreshCodeResult> CheckAsync(User user, string? sessionId = null, AdminVia? via = null)
    {
        var session = sessionId ?? await _test.WithDbAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).FirstAsync(Ct));
        await using var scope = _test.App.Services.CreateAsyncScope();
        var call = new AdminCall(scope.ServiceProvider, Caller(user, session), via ?? AdminVia.Page);
        var fresh = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Users.FirstAsync(u => u.Id == user.Id, Ct);
        return await FreshCode.CheckAsync(call, fresh, null, "test-code", Ct);
    }

    // Saved as if before the session began, so only what the settings say is tested.
    private async Task ReconfigureAsync(Action<OidcProviderSettings>? provider = null)
    {
        await _test.ConfigureAsync(provider: provider);
        await AgeSettingsAsync();
    }

    private Task<int> AgeSettingsAsync() =>
        UpdateAsync(db => db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct));

    private async Task SaveSettingsAsync(StepUpSettings settings)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, settings, Ct);
    }

    private async Task<AdminError?> SaveAsync(User admin, string session, StepUpSettings next, string? code)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await StepUpAdmin.SaveAsync(AdminCall.ForPage(scope.ServiceProvider, Caller(admin, session)), next, code, Ct);
    }

    private static string Code() => Totp.Code(Totp32, Totp.StepAt(DateTimeOffset.UtcNow));

    private Task<T> UpdateAsync<T>(Func<HomePortDb, Task<T>> change) => _test.WithDbAsync(change);

    private static async Task<Uri> StartConfirmAsync(HttpClient client, string returnTo = "/admin/plans/pl_1")
    {
        using var start = await client.GetAsync(new Uri("/oidc/keycloak/confirm?rd=" + Uri.EscapeDataString(returnTo), UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        return start.Headers.Location!;
    }

    private async Task<HttpResponseMessage> CallbackAsync(HttpClient client, Uri authorize)
    {
        var code = _test.Idp.Approve(authorize);
        var state = QueryHelpers.ParseQuery(authorize.Query)["state"].ToString();
        return await client.GetAsync(new Uri($"/api/v2/oidc/keycloak/callback?code={code}&state={state}", UriKind.Relative), Ct);
    }
}
