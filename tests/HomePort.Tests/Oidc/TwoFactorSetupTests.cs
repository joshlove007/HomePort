using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
using HomePort.Web.Users;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Confirming it's you before two-factor sign-in is set up, on the account page and through the API.</summary>
public sealed partial class TwoFactorSetupTests : IDisposable
{
    private const string Password = "Correct-horse-1";

    private static readonly Uri Page = new("/account/security", UriKind.Relative);

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData(GroupLevels.User, false)]
    [InlineData(GroupLevels.User, true)]
    [InlineData(GroupLevels.Admin, false)]
    [InlineData(GroupLevels.Admin, true)]
    public async Task Someone_with_a_password_gives_it_before_a_key_is_shown(int group, bool api)
    {
        var user = await AddAsync(group, Password);
        using var client = await _test.SignedInClientAsync(user);

        var (key, answer) = await StartAsync(client, api);
        Assert.Null(key);
        Assert.Contains(api ? "send your password as current_password" : "Confirm it's you before", answer, StringComparison.Ordinal);
        (key, answer) = await StartAsync(client, api, "wrong-password");
        Assert.Null(key);
        Assert.Contains(api ? "current_password isn't right" : "That password isn't right", answer, StringComparison.Ordinal);
        Assert.False(await _test.WithDbAsync(db => db.Secrets.AnyAsync(s => s.Name == TwoFactorCompatEndpoints.PendingSecretName(user.Id), Ct)));

        (key, answer) = await StartAsync(client, api, Password);
        Assert.True(await FinishAsync(client, api, key, answer));
        Assert.True(await HasCodeAsync(user));
    }

    [Theory]
    [InlineData(GroupLevels.User, false)]
    [InlineData(GroupLevels.User, true)]
    [InlineData(GroupLevels.Admin, false)]
    [InlineData(GroupLevels.Admin, true)]
    public async Task Someone_with_only_single_sign_on_signs_in_there_again(int group, bool api)
    {
        await _test.ConfigureAsync(provider: p => p.TrustProviderTwoFactor = true);
        var user = await AddAsync(group);
        await LinkAsync(user);
        using var client = await _test.SignedInClientAsync(user);

        var (key, answer) = await StartAsync(client, api);
        Assert.Null(key);
        Assert.Contains("oidc/keycloak/confirm?", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("current_password", answer, StringComparison.Ordinal);

        // An Admin's sign-in there also confirms sensitive actions, with its second step. So this needs it too.
        Assert.Equal(group == GroupLevels.Admin ? "mfa" : null, await ConfirmAsync(client, "pwd"));
        if (group == GroupLevels.Admin)
        {
            Assert.Null((await StartAsync(client, api)).Key);
            Assert.Null(await ConfirmAsync(client, "pwd", "mfa"));
        }

        // It's noted as what it was, and never as a second step without one.
        Assert.StartsWith(group == GroupLevels.Admin ? "mfa:keycloak#" : "sso:keycloak#", await _test.WithDbAsync(db => db.Sessions.Select(s => s.ConfirmedProvider).SingleAsync(Ct)), StringComparison.Ordinal);
        (key, answer) = await StartAsync(client, api);
        Assert.NotNull(key);

        // One use, also while the hours for changes on the admin pages run: another key takes another sign-in there.
        Assert.Null((await StartAsync(client, api: false)).Key);
        Assert.True(await FinishAsync(client, api, key, answer));
        Assert.True(await HasCodeAsync(user));
    }

    [Theory]
    [InlineData(GroupLevels.User, false)]
    [InlineData(GroupLevels.User, true)]
    [InlineData(GroupLevels.Admin, false)]
    [InlineData(GroupLevels.Admin, true)]
    public async Task Someone_with_neither_needs_to_have_just_signed_in(int group, bool api)
    {
        var user = await AddAsync(group);
        using var client = await _test.SignedInClientAsync(user);
        await SessionStartedAsync(TimeSpan.FromMinutes(11));
        var (key, answer) = await StartAsync(client, api);
        Assert.Null(key);
        Assert.Contains("in again", answer, StringComparison.Ordinal);

        await SessionStartedAsync(TimeSpan.FromMinutes(9));
        (key, answer) = await StartAsync(client, api);
        Assert.True(await FinishAsync(client, api, key, answer));
    }

    [Fact]
    public async Task A_set_up_without_a_confirmation_doesnt_count()
    {
        var user = await AddAsync(GroupLevels.User, Password);
        using var client = await _test.SignedInClientAsync(user);
        var secret = Totp.NewSecret();
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        var expires = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(
                TwoFactorCompatEndpoints.PendingSecretName(user.Id), $"{expires}|{step.ToString(CultureInfo.InvariantCulture)}|{secret}", Ct);
        }

        var put = await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret });
        var post = await SendAsync(client, HttpMethod.Post, "/api/v2/2fa", new { secret, code = Code(secret) });
        Assert.NotEqual(HttpStatusCode.OK, put.Status);
        Assert.NotEqual(HttpStatusCode.OK, post.Status);

        var token = _test.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("HomePort.Totp.Enroll").ToTimeLimitedDataProtector()
            .Protect($"{user.Id.ToString(CultureInfo.InvariantCulture)}:{secret}", TimeSpan.FromMinutes(10));
        using var posted = await SigninFixture.PostFormAsync(client, "203.0.113.8", Page, await client.GetStringAsync(Page, Ct), "totp-confirm", ("EnrollToken", token), ("ConfirmCode", Code(secret)));
        Assert.Contains("start again", await posted.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.False(await HasCodeAsync(user));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_set_up_only_counts_in_its_own_session_while_the_account_stays_the_same(bool api, bool otherSession)
    {
        var user = await AddAsync(GroupLevels.User, Password);
        using var client = await _test.SignedInClientAsync(user);
        using var other = await _test.SignedInClientAsync(user);
        var (key, answer) = await StartAsync(client, api, Password);
        Assert.NotNull(key);
        if (!otherSession)
        {
            await _test.WithDbAsync(db => db.Users.ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, User.NewSecurityStamp()), Ct));
        }

        Assert.False(await FinishAsync(otherSession ? other : client, api, key, answer));
        Assert.False(await HasCodeAsync(user));
    }

    [Fact]
    public async Task Somebody_the_provider_turns_away_without_a_code_can_set_one_up()
    {
        await _test.ConfigureAsync(provider: p => (p.TrustProviderTwoFactor, p.TwoFactor) = (false, OidcProviderSettings.TwoFactorEveryone));
        var user = await AddAsync(GroupLevels.User, Password);
        await LinkAsync(user);
        using var browser = _test.Client();
        using (await _test.SignInAsync(browser))
        {
            Assert.False(await _test.WithDbAsync(db => db.Sessions.AnyAsync(Ct)));
        }

        using var client = await _test.SignedInClientAsync(user);
        var (key, answer) = await StartAsync(client, api: false, Password);
        Assert.True(await FinishAsync(client, api: false, key, answer));
        Assert.True(await HasCodeAsync(user));
    }

    [Fact]
    public async Task Your_own_password_and_code_are_changed_on_the_account_page()
    {
        var admin = await AddAsync(GroupLevels.Admin, Password);
        using var client = await _test.SignedInClientAsync(admin);
        var (key, answer) = await StartAsync(client, api: false, Password);
        Assert.True(await FinishAsync(client, api: false, key, answer));
        var before = await _test.WithDbAsync(db => db.Users.Select(u => u.PasswordHash).SingleAsync(Ct));

        using var password = await AdminApiAsync(client, HttpMethod.Put, $"/users/{admin.Id}/password", new { password = "Another-horse-2" });
        using var reset = await AdminApiAsync(client, HttpMethod.Post, $"/users/{admin.Id}/reset-2fa", null);
        using var posted = await SigninFixture.PostFormAsync(client, "203.0.113.8", new Uri(TwoFactorReset.PathFor(admin.Id), UriKind.Relative), await client.GetStringAsync(Page, Ct), "unused");
        Assert.All([password, reset, posted], r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
        Assert.Contains("Account > Security", (await password.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal(before, await _test.WithDbAsync(db => db.Users.Select(u => u.PasswordHash).SingleAsync(Ct)));
        Assert.True(await HasCodeAsync(admin));

        // Somebody else's still works, and so does the command line.
        var bob = await _test.AddUserAsync("bob", GroupLevels.User, change: u => u.PasswordHash = UserRules.HashPassword(u, Password));
        using var helped = await AdminApiAsync(client, HttpMethod.Put, $"/users/{bob.Id}/password", new { password = "Another-horse-2" });
        using var helpedCode = await AdminApiAsync(client, HttpMethod.Post, $"/users/{bob.Id}/reset-2fa", null);
        Assert.All([helped, helpedCode], r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        await using var scope = _test.App.Services.CreateAsyncScope();
        Assert.Null(await UserSignIns.ResetTwoFactorAsync(scope.ServiceProvider, AdminCommands.Caller, admin.Id, Ct));
        Assert.False(await HasCodeAsync(admin));
    }

    [Fact]
    public async Task Tries_without_the_right_password_dont_use_up_the_set_ups()
    {
        using var client = await _test.SignedInClientAsync(await AddAsync(GroupLevels.User, Password));
        for (var i = 0; i < TwoFactorCompatEndpoints.SetupsPerHour + 1; i++)
        {
            Assert.Contains("send your password", (await StartAsync(client, api: true)).Answer, StringComparison.Ordinal);
        }

        Assert.NotNull((await StartAsync(client, api: true, Password)).Key);
    }

    private Task<User> AddAsync(int group, string? password = null) =>
        _test.AddUserAsync("alice", group, "alice@example.test", password is null ? null : u => u.PasswordHash = UserRules.HashPassword(u, password));

    // Linked, and the provider saved, the day before.
    private async Task LinkAsync(User user) => await _test.WithDbAsync(async db =>
    {
        db.ExternalLogins.Add(new ExternalLogin { Provider = "keycloak", Issuer = FakeIdp.Issuer, Subject = "sub-alice", UserId = user.Id, Linked = DateTime.UtcNow.AddDays(-1) });
        await db.SaveChangesAsync(Ct);
        return await db.Settings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Updated, DateTime.UtcNow.AddDays(-1)), Ct);
    });

    private Task<int> SessionStartedAsync(TimeSpan ago) =>
        _test.WithDbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Created, DateTime.UtcNow - ago), Ct));

    // "Confirm with Keycloak", and what it came back with.
    private async Task<string?> ConfirmAsync(HttpClient client, params string[] amr)
    {
        using var start = await client.GetAsync(new Uri($"/oidc/keycloak/confirm?signins=1&rd={Uri.EscapeDataString(OidcConfirm.SignInsPage)}", UriKind.Relative), Ct);
        var authorize = start.Headers.Location!;
        Assert.StartsWith(FakeIdp.Issuer, authorize.OriginalString, StringComparison.Ordinal);
        _test.Idp.Claims = FakeIdp.Person("sub-alice", "alice", null);
        _test.Idp.Claims["amr"] = amr;
        using var back = await client.GetAsync(
            new Uri($"/api/v2/oidc/keycloak/callback?code={_test.Idp.Approve(authorize)}&state={QueryHelpers.ParseQuery(authorize.Query)["state"]}", UriKind.Relative), Ct);
        return QueryHelpers.ParseQuery(back.Headers.Location!.OriginalString.Split('?', '#')[1]).TryGetValue(OidcConfirm.ResultParameter, out var result) ? result.ToString() : null;
    }

    // The key, when one is shown, and the page or the message.
    private static async Task<(string? Key, string Answer)> StartAsync(HttpClient client, bool api, string? password = null)
    {
        if (api)
        {
            var (status, body) = await SendAsync(client, HttpMethod.Post, "/api/v2/2fa/google", new { current_password = password });
            return status == HttpStatusCode.OK
                ? (body.GetProperty("response").GetProperty("data").GetProperty("secret").GetString(), string.Empty)
                : (null, body.GetProperty("response").GetProperty("message").GetString()!);
        }

        var page = await client.GetStringAsync(Page, Ct);
        using var started = await SigninFixture.PostFormAsync(client, "203.0.113.8", Page, page, "totp-start", ("StartPassword", password ?? string.Empty));
        var html = await started.Content.ReadAsStringAsync(Ct);
        return (Key().Match(html) is { Success: true } key ? key.Groups[1].Value : null, WebUtility.HtmlDecode(html));
    }

    private static async Task<bool> FinishAsync(HttpClient client, bool api, string? key, string started)
    {
        Assert.NotNull(key);
        if (api)
        {
            return (await SendAsync(client, HttpMethod.Put, "/api/v2/2fa", new { secret = key, code = Code(key) })).Status == HttpStatusCode.OK;
        }

        using var done = await SigninFixture.PostFormAsync(client, "203.0.113.8", Page, await client.GetStringAsync(Page, Ct), "totp-confirm",
            ("EnrollToken", Token().Match(started).Groups[1].Value), ("ConfirmCode", Code(key)));
        return (await done.Content.ReadAsStringAsync(Ct)).Contains("recovery codes", StringComparison.Ordinal);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(Ct));
    }

    private static async Task<HttpResponseMessage> AdminApiAsync(HttpClient client, HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, new Uri("/api/admin/v1" + path, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add("RequestVerificationToken", FormKey().Match(await client.GetStringAsync(Page, Ct)).Groups[1].Value);
        return await client.SendAsync(request, Ct);
    }

    private Task<bool> HasCodeAsync(User user) => _test.WithDbAsync(db => db.Secrets.AnyAsync(s => s.Name == PasswordSignIn.TotpSecretName(user.Id), Ct));

    private static string Code(string secret) => Totp.Code(secret, Totp.StepAt(DateTimeOffset.UtcNow));

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]* value=\"([^\"]+)\"")]
    private static partial Regex FormKey();

    [GeneratedRegex("hp-account-key\"[^>]*>([A-Z2-7]+)<")]
    private static partial Regex Key();

    [GeneratedRegex("name=\"EnrollToken\" value=\"([^\"]+)\"")]
    private static partial Regex Token();
}
