using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>
/// Confirming it's you before the sign-in settings change: Admin &gt; Sign-in and <c>PUT /api/v2/config</c>. And what the
/// Organizr API key can't do to an Admin's or Co-Admin's account.
/// </summary>
public sealed class SettingsConfirmTests : IDisposable
{
    private const string Password = "Correct-horse-1";
    private const string Next = "Another-horse-2";
    private static readonly Uri Config = new("/api/v2/config", UriKind.Relative);

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task The_config_api_leaves_an_admin_a_way_in()
    {
        var admin = await PersonAsync("alice", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);

        var (status, message) = await PutAsync(client, new() { ["authBackend"] = "ldap", ["authBackendHost"] = "ldaps://dc.example.test", ["authType"] = "external", ["current_password"] = Password });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(SignInMethods.NoAdminLeft, message);
        Assert.False((await SettingsAsync<LdapSettings>(LdapSettings.Section)).Enabled);
    }

    public static TheoryData<string, string> AskingKeys => new()
    {
        { ConfigUpdate.ApiKeyKey, "abcdefghij0123456789" },
        { "oidcEnabled", "true" },
        { "oidcGroupMappings", """{"everyone":0}""" },
        { "oidcDefaultGroupId", "1" },
        { "oidcEntraDiscoveryUrl", "https://id.example.test/.well-known/openid-configuration" },
        { "oidcEntraClientSecret", "synthetic" },
        { "authBackendHost", "ldaps://dc.example.test" },
        { "authBackend", "ldap" },
        { "ldapBindPassword", "synthetic" },
        { "registrationPassword", "synthetic" },
        { "loginAttempts", "99" },
        { "jellyfinURL", "https://media.example.test" },
        { "somethingHomePortDoesntKnow", "1" },
    };

    [Theory]
    [MemberData(nameof(AskingKeys))]
    public async Task A_session_confirms_before_a_config_key_that_decides_who_gets_in(string key, string value)
    {
        var admin = await PersonAsync("alice", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        await EveryTimeAsync();
        var before = await StateAsync();

        var (status, message) = await PutAsync(client, new() { [key] = value });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("send your password as current_password", message, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(client, new() { [key] = value, ["current_password"] = Next })).Status);
        // Something ordinary next to it doesn't get it through either, nor is it saved.
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(client, new() { [key] = value, ["title"] = "Mine" })).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await PutAsync(client, new() { ["authBackendHost"] = SecretStore.Masked })).Status);
        Assert.Equal(before, await StateAsync());

        Assert.Equal(HttpStatusCode.OK, (await PutAsync(client, new() { [key] = value, ["current_password"] = Password, ["code"] = "123456" })).Status);
        var after = await StateAsync();
        Assert.NotEqual(before, after);
        Assert.DoesNotContain("current_password", after, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", after, StringComparison.Ordinal);

        // Sent back as it reads, nothing changes and nothing is asked. A secret reads as the mask, so one that's sent asks again.
        var isSecret = SettingsMap.FindSecret(key) is not null;
        Assert.Equal(isSecret ? HttpStatusCode.Forbidden : HttpStatusCode.OK, (await PutAsync(client, new() { [key] = value })).Status);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(client, new() { [key] = isSecret ? SecretStore.Masked : value })).Status);
    }

    private Task<int> EveryTimeAsync() => _test.WithDbAsync(async db =>
    {
        await new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, Confirmed.EveryTime(), Ct);
        return 0;
    });

    [Fact]
    public async Task Ordinary_config_and_the_api_key_go_through_as_before()
    {
        var admin = await PersonAsync("alice", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(client, new() { ["title"] = "Mine", ["qBittorrentURL"] = "https://qbit.example.test", ["qBittorrentPassword"] = "synthetic" })).Status);

        // Scripts rotate the provider's secret with it.
        var key = await ApiKeyAsync();
        using var script = _test.App.CreateClient();
        script.DefaultRequestHeaders.Add("Token", key);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(script, new() { ["oidcEntraClientSecret"] = "synthetic-2" })).Status);
    }

    // Asking is the default: a key in a new section asks until it's added here and in ConfigUpdate.
    [Fact]
    public void Only_these_sections_dont_ask()
    {
        string[] ordinary = ["portal", "bookmarks", "avatars", "speedtest", "chat", "healthchecks", "shuckstop"];
        string[] pageText =
        [
            "signin.layout", "signin.resetText", "signin.forgotUsernameText", "signin.registerText", "signin.newTab",
            "oidc.autoRedirect", "oidc.autoRedirectProvider",
        ];
        Assert.All(SettingsMap.Settings, rule => Assert.Equal(
            !(rule.Section.StartsWith("homepage.", StringComparison.Ordinal) || ordinary.Contains(rule.Section) || pageText.Contains($"{rule.Section}.{rule.Property}")),
            ConfigUpdate.NeedsProof(rule.Key)));
        Assert.All(SettingsMap.Secrets, rule => Assert.Equal(!rule.Name.StartsWith("homepage.", StringComparison.Ordinal), ConfigUpdate.NeedsProof(rule.Key)));
        Assert.True(ConfigUpdate.NeedsProof(SettingsMap.AuthBackendKey));
        Assert.True(ConfigUpdate.NeedsProof(SettingsMap.LdapTypeKey));
    }

    [Fact]
    public async Task The_sign_in_page_asks_for_everything_but_its_wording()
    {
        var admin = await PersonAsync("alice", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        var caller = await CallerAsync(admin);

        Assert.Null(await SavePageAsync(caller, (signin, _) => (signin.Title, signin.ResetText) = ("Hello", "Lost it?")));
        Assert.Equal("Hello", (await SettingsAsync<SigninSettings>(SigninSettings.Section)).Title);

        Action<SigninSettings, LdapSettings>[] changes =
        [
            (signin, _) => signin.MaxLoginAttempts = 99,
            (signin, _) => signin.ResetUrl = "https://help.example.test",
            (signin, _) => signin.ForgotUsernameUrl = "https://help.example.test",
            (signin, _) => signin.RegisterUrl = "https://help.example.test",
            (signin, _) => signin.ReturnHosts = ["*.example.test"],
            (_, ldap) => ldap.Mode = LdapSettings.Both,
            (_, ldap) => ldap.Hosts = ["ldaps://dc.example.test"],
        ];
        foreach (var change in changes)
        {
            var before = await StateAsync();
            Assert.Equal("stepup.needs-2fa", (await SavePageAsync(caller, change))?.Code);
            Assert.Equal(before, await StateAsync());
        }

        Assert.Equal("stepup.needs-2fa", (await SavePageAsync(caller, (_, _) => { }, "synthetic"))?.Code);
        Assert.Equal("stepup.needs-2fa", (await NewKeyAsync(caller)).Error?.Code);

        // One password does for several saves here.
        await Confirmed.ForHoursAsync(_test.App.Services, caller, Ct);
        foreach (var change in changes)
        {
            Assert.Null(await SavePageAsync(caller, change));
        }

        Assert.NotNull((await NewKeyAsync(caller)).Key);
        await EveryTimeAsync();
        Assert.Equal("stepup.needs-2fa", (await NewKeyAsync(caller)).Error?.Code);

        var coAdmin = await PersonAsync("carol", GroupLevels.CoAdmin);
        using var other = await _test.SignedInClientAsync(coAdmin);
        Assert.Equal(403, (await NewKeyAsync(await CallerAsync(coAdmin))).Error?.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_api_key_and_admin_tokens_leave_admins_alone(bool withASession)
    {
        await PersonAsync("alice", GroupLevels.Admin);
        var bob = await PersonAsync("bob", GroupLevels.CoAdmin);
        var kid = await PersonAsync("kid", GroupLevels.User);
        // Somebody's own session doesn't speak for the key.
        using var client = withASession ? await _test.SignedInClientAsync(kid) : _test.App.CreateClient();
        client.DefaultRequestHeaders.Add("Token", await ApiKeyAsync());

        var before = await StateAsync();
        foreach (var body in new object[]
        {
            new { group_id = GroupLevels.User, current_password = Password },
            new { group_id = GroupLevels.Admin, current_password = Password },
            new { locked = true, current_password = Password },
            new { password = Next, current_password = Password },
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(client, HttpMethod.Put, $"/api/v2/users/{bob.Id}", body));
        }

        if (!withASession)
        {
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(client, HttpMethod.Put, $"/api/v2/users/{kid.Id}", new { group_id = GroupLevels.CoAdmin }));
        }

        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(client, HttpMethod.Delete, $"/api/v2/users/{bob.Id}", null));
        Assert.Equal(before, await StateAsync());

        // Everybody else is as before, and the new account's group decides too.
        var sam = await _test.AddUserAsync("sam", GroupLevels.User);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(client, HttpMethod.Put, $"/api/v2/users/{sam.Id}", new { group_id = GroupLevels.PowerUser }));
        Assert.Equal(HttpStatusCode.NoContent, await SendAsync(client, HttpMethod.Delete, $"/api/v2/users/{sam.Id}", null));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(client, HttpMethod.Post, "/api/v2/users", new { username = "new1", email = "new1@example.test", password = Next }));
        await _test.WithDbAsync(async db =>
        {
            await db.Groups.ExecuteUpdateAsync(s => s.SetProperty(g => g.IsDefault, g => g.Id == GroupLevels.CoAdmin), Ct);
            return 0;
        });
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(client, HttpMethod.Post, "/api/v2/users", new { username = "new2", email = "new2@example.test", password = Next }));
    }

    [Fact]
    public async Task A_session_confirms_before_adding_someone_while_co_admin_is_the_default_group()
    {
        var admin = await PersonAsync("alice", GroupLevels.Admin);
        using var client = await _test.SignedInClientAsync(admin);
        await _test.WithDbAsync(db => db.Groups.ExecuteUpdateAsync(s => s.SetProperty(g => g.IsDefault, g => g.Id == GroupLevels.CoAdmin), Ct));

        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(client, HttpMethod.Post, "/api/v2/users", new { username = "new1", email = "new1@example.test", password = Next }));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(client, HttpMethod.Post, "/api/v2/users", new { username = "new1", email = "new1@example.test", password = Next, current_password = Password }));
    }

    private Task<User> PersonAsync(string name, int group) => _test.AddUserAsync(name, group, name + "@example.test", u => u.PasswordHash = LocalPasswords.Hash(u, Password));

    private async Task<string> ApiKeyAsync()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Ct);
    }

    private async Task<T> SettingsAsync<T>(string section)
        where T : class, new()
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<T>(section, Ct);
    }

    private Task<CurrentUser> CallerAsync(User user) => _test.WithDbAsync(async db =>
        new CurrentUser(user.Id, user.Username, user.GroupId, (await db.Sessions.OrderBy(s => s.Created).LastAsync(s => s.UserId == user.Id, Ct)).Id));

    private async Task<AdminError?> SavePageAsync(CurrentUser caller, Action<SigninSettings, LdapSettings> change, string? bindPassword = SecretStore.Masked)
    {
        var (signin, ldap) = (await SettingsAsync<SigninSettings>(SigninSettings.Section), await SettingsAsync<LdapSettings>(LdapSettings.Section));
        change(signin, ldap);
        return await AdminPage.RunAsCallerAsync(_test.Scopes, caller, TimeProvider.System, (services, current) =>
            SigninSettingsAdmin.SaveAsync(AdminCall.ForPage(services, current), signin, ldap, bindPassword, null, "again", _ => { }, Ct));
    }

    private async Task<(string? Key, AdminError? Error)> NewKeyAsync(CurrentUser caller)
    {
        string? made = null;
        var error = await AdminPage.RunAsCallerAsync(_test.Scopes, caller, TimeProvider.System, (services, current) =>
            SigninSettingsAdmin.NewApiKeyAsync(AdminCall.ForPage(services, current), null, key => made = key, Ct));
        return (made, error);
    }

    private static async Task<(HttpStatusCode Status, string Message)> PutAsync(HttpClient client, JsonObject body)
    {
        using var response = await client.PutAsJsonAsync(Config, body, Ct);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("response").GetProperty("message").GetString() ?? string.Empty);
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    // Accounts, settings and secrets as saved.
    private Task<string> StateAsync() => _test.WithDbAsync(async db => string.Join('\n',
    [
        .. (await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(Ct)).Select(u => $"{u.Id} {u.Username} {u.Email} {u.GroupId} {u.Locked} {u.PasswordHash}"),
        .. (await db.Settings.AsNoTracking().OrderBy(s => s.Name).ToListAsync(Ct)).Select(s => s.Name + s.Json),
        .. (await db.Secrets.AsNoTracking().OrderBy(s => s.Name).ToListAsync(Ct)).Select(s => s.Name + s.ProtectedValue),
    ]));
}
