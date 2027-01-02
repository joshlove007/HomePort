using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Logbook;
using HomePort.Web.Mail;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.SelfService;
using HomePort.Web.Settings;
using HomePort.Web.Tabs;
using HomePort.Web.Users;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// Which changes on the admin pages and in the admin APIs ask the person to confirm it's them (docs/sso.md "What else asks
/// for it"), and which ones next to them don't.
/// </summary>
public sealed partial class AdminConfirmTests : IDisposable
{
    private const string Password = "Correct-horse-1";
    private const string GateUrl = "/api/admin/v1/gate";

    private readonly HomePortFactory _factory = new() { Settings = [("HomePort:PublicUrl", "https://portal.example.com")] };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Theory]
    [InlineData("gate: new app")]
    [InlineData("gate: server")]
    [InlineData("gate: address")]
    [InlineData("gate: session cookie")]
    [InlineData("gate: all cookies")]
    [InlineData("gate: another cookie")]
    [InlineData("gate: who's signed in")]
    [InlineData("gate: any certificate")]
    [InlineData("gate: header rule for the answers")]
    [InlineData("gate: header rule for the app")]
    [InlineData("gate: secret header rule for the app")]
    [InlineData("gate: header taken out for the app")]
    [InlineData("gate: changed header rule for the app")]
    [InlineData("gate: header rules for the app swapped")]
    [InlineData("gate: header no longer kept from the app")]
    [InlineData("gate: header rule for the app gone")]
    [InlineData("gate: header rules for other headers swapped")]
    [InlineData("gate: ordinary header rule gone")]
    [InlineData("gate: changed header rule")]
    [InlineData("gate: protection no longer sent")]
    [InlineData("gate: app's protection removed")]
    [InlineData("gate: more LAN")]
    [InlineData("gate: wider LAN")]
    [InlineData("import: more LAN")]
    [InlineData("gate: public")]
    [InlineData("gate: public path")]
    [InlineData("gate: LAN without sign-in")]
    [InlineData("gate: LAN list of its own")]
    [InlineData("gate: wider LAN list of its own")]
    [InlineData("gate: LAN list of its own gone")]
    [InlineData("import: LAN list of its own gone")]
    [InlineData("gate: LAN only, now with sign-in")]
    [InlineData("import: LAN only, now with sign-in")]
    [InlineData("gate: path only for the LAN, now with sign-in")]
    [InlineData("import: path only for the LAN gone")]
    [InlineData("gate: LAN only, off")]
    [InlineData("gate: stricter, and a path for the LAN")]
    [InlineData("gate: path for the LAN")]
    [InlineData("gate: path's sign-in gone")]
    [InlineData("gate: path's sign-in is the app's")]
    [InlineData("import: path's sign-in gone")]
    [InlineData("gate: public app back on")]
    [InlineData("import: public app back on")]
    [InlineData("gate: public and another server")]
    [InlineData("import: public")]
    [InlineData("tab: the app signs in")]
    [InlineData("import: header rule")]
    [InlineData("sign-in page: links")]
    [InlineData("import: new app")]
    [InlineData("import: server")]
    [InlineData("tab: app address")]
    [InlineData("mail: server")]
    [InlineData("mail: password")]
    [InlineData("mail: links")]
    [InlineData("mail: sender address")]
    [InlineData("recovery: registration")]
    [InlineData("recovery: admins")]
    [InlineData("recovery: portal")]
    [InlineData("attributes")]
    [InlineData("audit: shorter")]
    [InlineData("audit: no longer forever")]
    [InlineData("forward auth: host")]
    [InlineData("forward auth: page")]
    [InlineData("alerts: event off")]
    [InlineData("alerts: channel off")]
    [InlineData("alerts: fewer people")]
    [InlineData("alerts: more tries")]
    [InlineData("alerts: another webhook")]
    [InlineData("alerts: another signing secret")]
    [InlineData("alerts: another ntfy token")]
    [InlineData("alerts: no ntfy token")]
    [InlineData("alerts: no LAN addresses")]
    [InlineData("alerts: the same webhook")]
    [InlineData("alerts: the same signing secret")]
    [InlineData("alerts: the same ntfy topic")]
    [InlineData("alerts: the same ntfy token")]
    [InlineData("alerts: someone else too")]
    [InlineData("alerts: channel on")]
    [InlineData("alerts: another ntfy server")]
    [InlineData("alerts: ntfy on the LAN")]
    [InlineData("logbook: shorter")]
    [InlineData("logbook: later silence warning")]
    [InlineData("groups: co-admin by default")]
    public async Task These_changes_ask_first(string change)
    {
        var caller = await SetUpAsync();
        await StartAsync(change);
        var before = await StateAsync();

        var refused = await RunAsync(change, caller);
        Assert.Equal("stepup.needs-2fa", refused?.Code);
        Assert.Equal(before, await StateAsync());

        Confirmed.Again(_factory.Services, caller);
        Assert.Null(await RunAsync(change, caller));
        Assert.NotEqual(before, await StateAsync());
    }

    [Theory]
    [InlineData("gate: who gets in")]
    [InlineData("gate: off")]
    [InlineData("gate: path with sign-in")]
    [InlineData("gate: public, now with sign-in")]
    [InlineData("gate: public, now LAN only")]
    [InlineData("gate: LAN, now with sign-in")]
    [InlineData("import: public, now with sign-in")]
    [InlineData("import: LAN, now with sign-in")]
    [InlineData("tab: HomePort signs in again")]
    [InlineData("gate: shorter LAN list of its own")]
    [InlineData("gate: LAN list of its own as one network")]
    [InlineData("gate: wider LAN list where nothing goes by the LAN")]
    [InlineData("gate: the LAN in halves")]
    [InlineData("gate: LAN list of its own in another order")]
    [InlineData("gate: LAN list of its own, within the gate's")]
    [InlineData("import: shorter LAN list of its own")]
    [InlineData("gate: less LAN")]
    [InlineData("gate: narrower LAN")]
    [InlineData("gate: not running")]
    [InlineData("import: less LAN")]
    [InlineData("gate: less for the app")]
    [InlineData("sign-in page: words")]
    [InlineData("import: who gets in")]
    [InlineData("mail: sender")]
    [InlineData("recovery: words")]
    [InlineData("recovery: off")]
    [InlineData("audit: longer")]
    [InlineData("audit: forever")]
    [InlineData("forward auth: fewer hosts")]
    [InlineData("alerts: more")]
    [InlineData("logbook: longer")]
    [InlineData("logbook: earlier silence warning")]
    [InlineData("groups: ordinary by default")]
    public async Task These_changes_next_to_them_do_not(string change)
    {
        var caller = await SetUpAsync();
        await StartAsync(change);
        var before = await StateAsync();

        Assert.Null(await RunAsync(change, caller));
        Assert.NotEqual(before, await StateAsync());
    }

    [Fact]
    public async Task Who_opens_an_app_without_signing_in_has_its_own_choice()
    {
        var caller = await SetUpAsync();
        async Task ChooseAsync(ConfirmChoice access, ConfirmChoice addresses)
        {
            var settings = new StepUpSettings();
            settings.Choose(ConfirmGroup.AppAccess, access);
            settings.Choose(ConfirmGroup.Addresses, addresses);
            await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, settings, Ct));
        }

        await ChooseAsync(ConfirmChoice.Never, ConfirmChoice.Follow);
        Assert.Equal("stepup.needs-2fa", (await RunAsync("gate: public and another server", caller))?.Code);
        Assert.Null(await RunAsync("gate: public", caller));
        Assert.Equal("stepup.needs-2fa", (await RunAsync("gate: server", caller))?.Code);

        await ChooseAsync(ConfirmChoice.EveryTime, ConfirmChoice.Never);
        Assert.Null(await RunAsync("gate: server", caller));
        // Stricter, so nobody is asked.
        Assert.Null(await RunAsync("gate: back to sign-in", caller));
        Assert.Equal("stepup.needs-2fa", (await RunAsync("gate: LAN without sign-in", caller))?.Code);

        // The hours do for the server, not for the mode; one answer does for both.
        await ChooseAsync(ConfirmChoice.EveryTime, ConfirmChoice.Follow);
        await Confirmed.ForHoursAsync(_factory.Services, caller, Ct);
        Assert.Equal("stepup.needs-2fa", (await RunAsync("gate: LAN without sign-in", caller))?.Code);
        Confirmed.Again(_factory.Services, caller);
        Assert.Null(await RunAsync("gate: LAN without sign-in", caller));
    }

    [Fact]
    public async Task One_answer_does_for_both_groups_when_each_asks_every_time()
    {
        var caller = await SetUpAsync();
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, Confirmed.EveryTime(), Ct));

        Assert.Equal("stepup.needs-2fa", (await RunAsync("gate: public and another server", caller))?.Code);
        Confirmed.Again(_factory.Services, caller);
        Assert.Null(await RunAsync("gate: public and another server", caller));
    }

    [Fact]
    public async Task The_api_asks_for_who_opens_an_app_and_one_password_does_for_all_of_a_change()
    {
        await SetUpAsync();
        using var client = await _factory.SignedInClientAsync(await UserAsync("alice"));
        var path = $"{GateUrl}/apps/{await _factory.QueryAsync(db => db.GatedApps.Select(a => a.Id).SingleAsync(Ct))}";
        var settings = new StepUpSettings();
        settings.Choose(ConfirmGroup.AppAccess, ConfirmChoice.EveryTime);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, settings, Ct));
        var before = await StateAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { mode = "open" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { mode = "lan", lanNetworks = (string[])["192.168.9.0/24"], currentPassword = "wrong" })).Status);
        Assert.Equal(before, await StateAsync());
        var (status, body) = await SendAsync(client, HttpMethod.Patch, path, new { mode = "open", upstream = "http://192.168.0.98/", currentPassword = Password });
        Assert.True(status == HttpStatusCode.OK, body);

        // Now the hours run: they do for another server, and the mode still asks every time.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, path, new { mode = "open", upstream = "http://192.168.0.97/" })).Status);
        // Stricter, so it doesn't ask; only at home and then from anywhere with sign-in does.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, path, new { mode = "lan" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, path, new { mode = "lan-only" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { mode = "gate" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { enabled = false })).Status);
        (status, body) = await SendAsync(client, HttpMethod.Patch, path, new { enabled = false, currentPassword = Password });
        Assert.True(status == HttpStatusCode.OK, body);
    }

    [Fact]
    public async Task What_opens_is_said_with_the_first_question_whichever_it_is()
    {
        var caller = await SetUpAsync();

        Assert.Equal("This lets anyone open app.example.com without signing in.", (await RunAsync("gate: public", caller))?.Ask?.Why);
        Assert.Equal("This lets anyone open app.example.com without signing in.", (await RunAsync("import: public", caller))?.Ask?.Why);
        Assert.Equal("This lets anyone open app.example.com without signing in.", (await RunAsync("tab: the app signs in", caller))?.Ask?.Why);
        var both = (await RunAsync("gate: public and another server", caller))?.Ask;
        Assert.Equal((ConfirmGroup.Addresses, "This lets anyone open app.example.com without signing in."), (both!.Group, both.Why));
        Assert.Null((await RunAsync("gate: server", caller))!.Ask!.Why);
    }

    [Fact]
    public async Task The_api_asks_before_it_takes_a_paths_sign_in_away()
    {
        await SetUpAsync();
        using var client = await _factory.SignedInClientAsync(await UserAsync("alice"));
        await _factory.UpdateAsync(async db =>
        {
            var app = await db.GatedApps.SingleAsync(Ct);
            (app.Mode, app.PathRules) = (GateMode.Lan, [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn }]);
            await db.SaveChangesAsync(Ct);
        });
        var path = $"{GateUrl}/apps/{await _factory.QueryAsync(db => db.GatedApps.Select(a => a.Id).SingleAsync(Ct))}";
        var import = new { format = "homeport-gate/1.1", apps = new[] { new { host = "app.example.com", paths = Array.Empty<object>() } } };
        var before = await StateAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { paths = Array.Empty<object>() })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { paths = new[] { new { prefix = "/admin", access = "app" } } })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Post, GateUrl + "/import?preview=false", import)).Status);
        Assert.Equal(before, await StateAsync());
        var (status, body) = await SendAsync(client, HttpMethod.Patch, path, new { paths = Array.Empty<object>(), currentPassword = Password });
        Assert.True(status == HttpStatusCode.OK, body);
    }

    [Theory]
    [InlineData(GateMode.Open, true)]
    [InlineData(GateMode.Lan, true)]
    [InlineData(GateMode.Gate, false)]
    public async Task The_api_asks_before_it_turns_an_app_on_that_somebody_opens_without_signing_in(GateMode mode, bool asks)
    {
        await SetUpAsync();
        using var client = await _factory.SignedInClientAsync(await UserAsync("alice"));
        await _factory.UpdateAsync(db => db.GatedApps.ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, false).SetProperty(a => a.Mode, mode), Ct));
        var settings = new StepUpSettings();
        settings.Choose(ConfirmGroup.AppAccess, ConfirmChoice.EveryTime);
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(StepUpSettings.Section, settings, Ct));
        var path = $"{GateUrl}/apps/{await _factory.QueryAsync(db => db.GatedApps.Select(a => a.Id).SingleAsync(Ct))}";

        var (status, body) = await SendAsync(client, HttpMethod.Patch, path, new { enabled = true });

        Assert.True(status == (asks ? HttpStatusCode.Forbidden : HttpStatusCode.OK), body);
        Assert.Equal(!asks, await _factory.QueryAsync(db => db.GatedApps.Select(a => a.Enabled).SingleAsync(Ct)));
        if (asks)
        {
            Assert.Contains("currentPassword", body, StringComparison.Ordinal);
            (status, body) = await SendAsync(client, HttpMethod.Patch, path, new { enabled = true, currentPassword = Password });
            Assert.True(status == HttpStatusCode.OK, body);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, path, new { enabled = false })).Status);
        }
    }

    // Saving a page as it is asks for nothing.
    [Theory]
    [InlineData("gate: nothing")]
    [InlineData("gate: a slash after the server")]
    [InlineData("mail: nothing")]
    [InlineData("mail: no password where none is stored")]
    [InlineData("recovery: nothing")]
    [InlineData("alerts: nothing")]
    [InlineData("alerts: nothing where nothing is stored")]
    public async Task Saving_something_unchanged_does_not_ask(string change) => Assert.Null(await RunAsync(change, await SetUpAsync()));

    [Fact]
    public async Task One_confirmation_covers_the_next_saves_of_the_same_session()
    {
        var caller = await SetUpAsync();
        await Confirmed.ForHoursAsync(_factory.Services, caller, Ct);

        Assert.Null(await RunAsync("gate: server", caller));
        Assert.Null(await RunAsync("mail: server", caller));

        await _factory.UpdateAsync(db =>
        {
            db.Sessions.Add(new Session { Id = "another", UserId = caller.Id!.Value, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });
        Assert.Equal("stepup.needs-2fa", (await RunAsync("audit: shorter", caller with { SessionId = "another" }))?.Code);
    }

    [Fact]
    public async Task Tokens_the_command_line_and_the_first_setup_have_their_own_rules()
    {
        var caller = await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();

        Assert.NotNull(await AdminCall.ForPage(scope.ServiceProvider, caller).ConfirmAsync(ConfirmGroup.Addresses, Ct));
        Assert.NotNull(await new AdminCall(scope.ServiceProvider, caller, new AdminVia(AdminVia.Api)).ConfirmAsync(ConfirmGroup.Addresses, Ct));
        Assert.Null(await AdminCall.ForCommandLine(scope.ServiceProvider).ConfirmAsync(ConfirmGroup.Addresses, Ct));
        Assert.Null(await new AdminCall(scope.ServiceProvider, caller, AdminVia.SetupToken).ConfirmAsync(ConfirmGroup.Addresses, Ct));
        Assert.Null(await new AdminCall(scope.ServiceProvider, caller with { IsScopedToken = true }, AdminVia.Token(1, "script"), new HashSet<string>()).ConfirmAsync(ConfirmGroup.Addresses, Ct));
    }

    [Fact]
    public async Task A_session_sends_its_password_along_in_the_gate_api()
    {
        await SetUpAsync();
        using var client = await _factory.SignedInClientAsync(await UserAsync("alice"));
        var id = await _factory.QueryAsync(db => db.GatedApps.Select(a => a.Id).SingleAsync(Ct));
        var path = $"{GateUrl}/apps/{id}";
        var before = await StateAsync();

        var (status, body) = await SendAsync(client, HttpMethod.Patch, path, new { upstream = "http://192.168.0.99/" });
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("send your password as currentPassword", body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { upstream = "http://192.168.0.99/", currentPassword = "wrong" })).Status);
        var rules = new[] { new { on = "response", action = "set", name = "Link", value = "</app.css>; rel=preload" } };
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { headerRules = rules })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { headerRules = Array.Empty<object>() })).Status);
        var forTheApp = new[] { new { on = "request", action = "set", name = "X-Team", value = "guest" } };
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, path, new { headerRules = forTheApp })).Status);
        var sameApp = new { format = "homeport-gate/1.1", apps = new[] { new { host = "app.example.com", upstream = "http://192.168.0.20:8989/", group = "User", headerRules = forTheApp } } };
        (status, body) = await SendAsync(client, HttpMethod.Post, GateUrl + "/import?preview=false", sameApp);
        Assert.True(status == HttpStatusCode.Forbidden, body);
        var import = new { format = "homeport-gate/1", apps = new[] { new { host = "new.example.com", upstream = "http://192.168.0.31/", group = "User" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Post, GateUrl + "/import?preview=false", import)).Status);
        Assert.Equal(before, await StateAsync());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, path, new { enabled = false })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, path, new { upstream = "http://192.168.0.99/", currentPassword = Password })).Status);
        (status, body) = await SendAsync(client, HttpMethod.Post, GateUrl + "/import?preview=false", new { import.format, import.apps, currentPassword = Password });
        Assert.True(status == HttpStatusCode.OK, body);
        Assert.Equal(["http://192.168.0.31/", "http://192.168.0.99/"], await _factory.QueryAsync(db => db.GatedApps.Select(a => a.BackendUrl).Order().ToListAsync(Ct)));
    }

    [Fact]
    public async Task A_session_sends_its_password_along_to_add_a_LAN_network()
    {
        await SetUpAsync();
        using var client = await _factory.SignedInClientAsync(await UserAsync("alice"));
        const string Path = GateUrl + "/settings";
        var before = await StateAsync();

        string[] added = ["192.168.0.0/24", "10.1.0.0/24", "192.168.7.0/24"];
        var (status, body) = await SendAsync(client, HttpMethod.Put, Path, new { lanNetworks = added });
        Assert.True(status == HttpStatusCode.Forbidden, body);
        Assert.Contains("send your password as currentPassword", body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, Path, new { lanNetworks = added, currentPassword = "wrong" })).Status);
        // A wider one counts as new.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, Path, new { lanNetworks = (string[])["192.168.0.0/16"] })).Status);
        Assert.Equal(before, await StateAsync());

        (status, body) = await SendAsync(client, HttpMethod.Put, Path, new { lanNetworks = added, currentPassword = Password });
        Assert.True(status == HttpStatusCode.OK, body);
        // Taking networks away only tightens access.
        (status, body) = await SendAsync(client, HttpMethod.Put, Path, new { lanNetworks = (string[])["10.1.0.0/24"] });
        Assert.True(status == HttpStatusCode.OK, body);
    }

    [Fact]
    public async Task A_session_sends_its_password_along_for_the_default_group()
    {
        await SetUpAsync();
        using var client = await _factory.SignedInClientAsync(await UserAsync("alice"));
        var before = await StateAsync();
        const string Group = "/api/admin/v1/groups/1";

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Patch, Group, new Dictionary<string, object> { ["default"] = true })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, "/api/v2/groups/1", new Dictionary<string, object> { ["default"] = 1 })).Status);
        Assert.Equal(before, await StateAsync());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Patch, Group, new Dictionary<string, object> { ["default"] = true, ["currentPassword"] = Password })).Status);
        Assert.Equal(GroupLevels.CoAdmin, await _factory.QueryAsync(db => db.Groups.Where(g => g.IsDefault).Select(g => g.Id).SingleAsync(Ct)));
        // Back to an ordinary group: nothing to confirm.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, $"/api/v2/groups/{GroupLevels.User}", new Dictionary<string, object> { ["default"] = 1 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, "/api/v2/groups/1", new Dictionary<string, object> { ["default"] = 1, ["current_password"] = Password })).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_api_key_and_admin_tokens_write_ordinary_config_and_rotate_client_secrets(bool withASession)
    {
        await SetUpAsync();
        using var client = withASession ? await _factory.SignedInClientAsync(await UserAsync("alice")) : _factory.CreateClient();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            client.DefaultRequestHeaders.Add("Token", await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Ct));
        }

        var before = await StateAsync();
        foreach (var (key, value) in new[]
        {
            ("oidcEntraDiscoveryUrl", "https://id.example.test/.well-known/openid-configuration"), ("oidcEnabled", "true"), ("authBackendHost", "ldaps://dc.example.test"),
            ("registrationPassword", "synthetic-new"), ("jellyfinURL", "https://media.example.test"),
            ("loginResetUrl", "https://reset.example.test"), ("loginRegisterUrl", "https://register.example.test"), ("loginForgotUsernameUrl", "https://username.example.test"), ("somethingHomePortDoesntKnow", "1"),
        })
        {
            // Its own password next to the key adds nothing.
            var (status, body) = await SendAsync(client, HttpMethod.Put, "/api/v2/config", new Dictionary<string, string> { [key] = value, ["title"] = "Mine", ["current_password"] = Password });
            Assert.True(status == HttpStatusCode.Forbidden, key + body);
            Assert.Contains("be changed with the API key", body, StringComparison.Ordinal);
        }

        Assert.Equal(before, await StateAsync());
        var (groups, refused) = await SendAsync(client, HttpMethod.Put, "/api/v2/groups/1", new Dictionary<string, object> { ["default"] = 1, ["current_password"] = Password });
        Assert.True(groups == HttpStatusCode.Forbidden, refused);

        var allowed = new Dictionary<string, string>
        {
            ["title"] = "Mine", ["qBittorrentURL"] = "https://qbit.example.test", ["oidcEntraClientSecret"] = "synthetic-1", ["oidcEntraClientSecretExpires"] = "2030-01-31",
            ["oidcSynologyClientSecret"] = "synthetic-2",
        };
        var (saved, message) = await SendAsync(client, HttpMethod.Put, "/api/v2/config", allowed);
        Assert.True(saved == HttpStatusCode.OK, message);
    }

    // The settings, apps and default group as they are before each change.
    private async Task<CurrentUser> SetUpAsync()
    {
        var alice = await _factory.AddUserAsync("alice", GroupLevels.Admin);
        var bob = await _factory.AddUserAsync("bob", GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            await db.Users.Where(u => u.Id == alice.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, LocalPasswords.Hash(alice, Password)), Ct);
            var store = new SettingsStore(db, TimeProvider.System);
            var gate = await store.GetAsync<GateSettings>(GateSettings.Section, Ct);
            (gate.ProxyEnabled, gate.Hosts, gate.LanNetworks) = (true, ["one.example.com", "two.example.com"], ["192.168.0.0/24", "10.1.0.0/24"]);
            await store.SaveAsync(GateSettings.Section, gate, Ct);
            await store.SaveAsync(MailSettings.Section, new MailSettings { Host = "smtp.example.com", FromAddress = "homeport@example.com" }, Ct);
            await store.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationPassword }, Ct);
            await store.SaveAsync(SecurityAlertSettings.Section, new SecurityAlertSettings
            {
                ImportRun = false,
                Email = new() { Enabled = true, UserIds = [alice.Id, bob.Id] },
                Webhook = new() { Enabled = true, Host = "hooks.example.com", AllowLan = true },
                Ntfy = new() { Enabled = true, Server = "https://ntfy.example.com" },
            }, Ct);
            db.Secrets.RemoveRange(db.Secrets);
            db.GatedApps.Add(new GatedApp { Host = "app.example.com", BackendUrl = "http://192.168.0.20:8989/", MinGroupId = GroupLevels.User, SendIdentityHeaders = false, ForwardCookies = GateCookieForwarding.OnlyNamed, CookieAllowList = ["lang"],
                HeaderRules = [Answer("Strict-Transport-Security", "max-age=600"), Answer("X-Frame-Note", "one"), ToApp("X-Theme", "dark"), ToApp("X-Theme", "light"), ToApp("X-Team", null, GateHeaderAction.Remove)] });
            await db.SaveChangesAsync(Ct);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await secrets.SetAsync(SecurityAlertSettings.WebhookUrlName, "https://hooks.example.com/one", Ct);
        await secrets.SetAsync(SecurityAlertSettings.WebhookSecretName, "synthetic-signing-secret", Ct);
        await secrets.SetAsync(SecurityAlertSettings.NtfyTopicName, "synthetic-topic", Ct);
        await secrets.SetAsync(SecurityAlertSettings.NtfyTokenName, "synthetic-ntfy", Ct);
        await secrets.SetAsync(SelfServiceSettings.RegistrationPasswordSecret, "synthetic", Ct);
        await _factory.UpdateAsync(db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = "alices-session", UserId = alice.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(alice.Id, alice.Username, GroupLevels.Admin, "alices-session");
    }

    // The app as it is before the change, when that isn't how SetUpAsync leaves it.
    private async Task StartAsync(string change)
    {
        Action<GatedApp>? set = change switch
        {
            "gate: LAN list of its own" => a => a.Mode = GateMode.Lan,
            "gate: wider LAN list of its own" => a => (a.Mode, a.LanCidrs) = (GateMode.Lan, ["192.168.9.0/24"]),
            "gate: wider LAN list where nothing goes by the LAN" => a => a.LanCidrs = ["192.168.9.0/24"],
            "gate: shorter LAN list of its own" or "gate: LAN list of its own in another order" or "import: shorter LAN list of its own" or "gate: LAN list of its own as one network" => a => (a.Mode, a.LanCidrs) = (GateMode.Lan, ["192.168.9.0/24", "192.168.8.0/24"]),
            "gate: LAN list of its own gone" or "import: LAN list of its own gone" => a => (a.Mode, a.LanCidrs) = (GateMode.Lan, ["192.168.0.0/25"]),
            "gate: LAN only, now with sign-in" or "import: LAN only, now with sign-in" or "gate: LAN only, off" => a => a.Mode = GateMode.LanOnly,
            "gate: path only for the LAN, now with sign-in" or "import: path only for the LAN gone" => a => a.PathRules = [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.LanOnly }],
            "gate: stricter, and a path for the LAN" => a => (a.Mode, a.PathRules) = (GateMode.Open, [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn }]),
            "gate: public, now with sign-in" or "gate: public, now LAN only" or "import: public, now with sign-in" or "tab: HomePort signs in again" => a => a.Mode = GateMode.Open,
            "gate: LAN, now with sign-in" or "import: LAN, now with sign-in" => a => a.Mode = GateMode.Lan,
            _ => null,
        };
        if (set is not null)
        {
            await _factory.UpdateAsync(async db =>
            {
                set(await db.GatedApps.SingleAsync(Ct));
                await db.SaveChangesAsync(Ct);
            });
        }
    }

    private static GateHeaderRule Answer(string name, string? value, GateHeaderAction action = GateHeaderAction.Set) =>
        new() { Direction = GateHeaderDirection.Response, Action = action, Name = name, Value = value };

    private static GateHeaderRule ToApp(string name, string? value, GateHeaderAction action = GateHeaderAction.Set, bool secret = false) =>
        new() { Direction = GateHeaderDirection.Request, Action = action, Name = name, Value = value, Secret = secret };

    private Task<User> UserAsync(string name) => _factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == name, Ct));

    private Task<AdminError?> RunAsync(string change, CurrentUser caller) =>
        AdminPage.RunAsCallerAsync(_factory.Services.GetRequiredService<IServiceScopeFactory>(), caller, TimeProvider.System, async (services, current) =>
        {
            // One for the whole change, as the pages have it.
            var call = AdminCall.ForPage(services, current) with { Confirmation = new Confirmation(null) };
            var options = services.GetRequiredService<HomePortOptions>();
            var store = services.GetRequiredService<SettingsStore>();

            async Task<AdminError?> Gate(Action<GateAppForm> edit, bool isNew = false)
            {
                var form = isNew
                    ? new GateAppForm { Host = "new.example.com", BackendUrl = "http://192.168.0.30/" }
                    : GateAdmin.ToForm(await call.Db.GatedApps.AsNoTracking().SingleAsync(Ct), new HashSet<int>(), new HashSet<int>());
                edit(form);
                return await GateAdmin.SaveAppAsync(call.Db, current, TimeProvider.System, options, form, (group, token) => call.ConfirmAsync(group, token), services.GetRequiredService<SecretStore>());
            }

            async Task PathForSignInAsync(GateMode mode)
            {
                var app = await call.Db.GatedApps.SingleAsync(Ct);
                (app.Mode, app.PathRules) = (mode, [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn }]);
                await call.Db.SaveChangesAsync(Ct);
                call.Db.ChangeTracker.Clear();
            }

            Task<AdminError?> Lan(string networks, bool on = true) => GateAdmin.SaveSettingsAsync(call.Db, current, TimeProvider.System, options, on, networks, token => call.ConfirmAsync(ConfirmGroup.Addresses, token));

            async Task<AdminError?> ImportLan(params string[] networks) =>
                (await GateImport.ImportAsync(call.Db, current, TimeProvider.System, options,
                    $$"""{ "format": "homeport-gate/1.1", "lanNetworks": {{JsonSerializer.Serialize(networks)}}, "apps": [] }""", (group, token) => call.ConfirmAsync(group, token))).Error;

            async Task<AdminError?> Import(string app) =>
                (await GateImport.ImportAsync(call.Db, current, TimeProvider.System, options, $$"""{ "format": "homeport-gate/1.1", "apps": [{{app}}] }""", (group, token) => call.ConfirmAsync(group, token))).Error;

            async Task<AdminError?> Mail(Action<MailSettings> edit, string? password = SecretStore.Masked)
            {
                var settings = await store.GetAsync<MailSettings>(MailSettings.Section, Ct);
                edit(settings);
                return await MailAdmin.SaveAsync(call, settings, password, Ct);
            }

            async Task<AdminError?> Recovery(Action<SelfServiceSettings> edit)
            {
                var settings = await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, Ct);
                edit(settings);
                return await SelfServiceAdmin.SaveAsync(services, current, settings, SecretStore.Masked, token => call.ConfirmAsync(ConfirmGroup.SignIn, token));
            }

            async Task<AdminError?> Alerts(Action<SecurityAlertSettings> edit, string? webhook = SecretStore.Masked, string? signing = SecretStore.Masked, string? ntfy = SecretStore.Masked, string? topic = SecretStore.Masked)
            {
                var settings = await store.GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, Ct);
                edit(settings);
                return await SecurityAlertsAdmin.SaveAsync(call, settings, new SecurityAlertSecrets(webhook, signing, topic, ntfy));
            }

            async Task AlertsAreAsync(Action<SecurityAlertSettings> edit)
            {
                var settings = await store.GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, Ct);
                edit(settings);
                await store.SaveAsync(SecurityAlertSettings.Section, settings, Ct);
            }

            Task<AdminError?> Retention(int days) => AuditRetention.SetDaysAsync(call.Db, current, days, TimeProvider.System, token => call.ConfirmAsync(ConfirmGroup.Mail, token), Ct);
            async Task<AdminError?> SignInPage(Action<SigninSettings> edit)
            {
                var (form, ldap) = (await store.GetAsync<SigninSettings>(SigninSettings.Section, Ct), await store.GetAsync<LdapSettings>(LdapSettings.Section, Ct));
                edit(form);
                return await SigninSettingsAdmin.SaveAsync(call, form, ldap, SecretStore.Masked, null, "", _ => { }, Ct);
            }

            Task<AdminError?> Forward(string hosts, string? page = null) =>
                ForwardAuthPage.SaveSettingsAsync(call.Db, current, TimeProvider.System, hosts, page is not null, page, null, token => call.ConfirmAsync(ConfirmGroup.Addresses, token));
            async Task<AdminError?> Default(int group) =>
                (await GroupsAdmin.UpdateAsync(call, group, new GroupsAdmin.GroupEdit(MakeDefault: true), requireImage: false, Ct)).Error;

            switch (change)
            {
                case "gate: new app": return await Gate(_ => { }, isNew: true);
                case "gate: server": return await Gate(f => f.BackendUrl = "http://192.168.0.99/");
                case "gate: address": return await Gate(f => f.Host = "moved.example.com");
                case "gate: session cookie": return await Gate(f => f.PassPortalCookies = true);
                case "gate: all cookies": return await Gate(f => f.ForwardCookies = GateCookieForwarding.All);
                case "gate: another cookie": return await Gate(f => f.CookieAllowList = "lang, session");
                case "gate: who's signed in": return await Gate(f => f.SendIdentityHeaders = true);
                case "gate: any certificate": return await Gate(f => f.AcceptAnyCertificate = true);
                case "gate: header rule for the answers": return await Gate(f => f.HeaderRules.Add(Answer("Link", "</app.css>; rel=preload")));
                case "gate: changed header rule": return await Gate(f => f.HeaderRules[1].Value = "two");
                case "gate: protection no longer sent": return await Gate(f => f.HeaderRules.RemoveAt(0));
                case "gate: app's protection removed": return await Gate(f => f.HeaderRules.Add(Answer("X-Content-Type-Options", null, GateHeaderAction.Remove)));
                case "gate: ordinary header rule gone": return await Gate(f => f.HeaderRules.RemoveAt(1));
                case "gate: header rule for the app": return await Gate(f => f.HeaderRules.Add(ToApp("X-Team", "guest")));
                case "gate: secret header rule for the app": return await Gate(f => f.HeaderRules.Add(ToApp("Authorization", "synthetic", secret: true)));
                case "gate: header taken out for the app": return await Gate(f => f.HeaderRules.Add(ToApp("Authorization", null, GateHeaderAction.Remove)));
                case "gate: changed header rule for the app": return await Gate(f => f.HeaderRules[2].Value = "blue");
                case "gate: header rules for the app swapped": return await Gate(f => f.HeaderRules.Reverse(2, 2));
                case "gate: header rules for other headers swapped": return await Gate(f => f.HeaderRules.Reverse(3, 2));
                case "gate: header rule for the app gone": return await Gate(f => f.HeaderRules.RemoveAt(2));
                case "gate: header no longer kept from the app": return await Gate(f => f.HeaderRules.RemoveAt(4));
                case "gate: a slash after the server":
                    await call.Db.GatedApps.ExecuteUpdateAsync(s => s.SetProperty(a => a.BackendUrl, "http://192.168.0.20:8989"), Ct);
                    return await Gate(f => f.ActivityTimeoutSeconds = 45);
                case "import: header rule": return await Import("""{ "host": "app.example.com", "headerRules": [{ "on": "response", "action": "set", "name": "Link", "value": "</a.css>" }] }""");
                case "sign-in page: links": return await SignInPage(s => s.ResetUrl = "https://reset.example.net");
                case "sign-in page: words": return await SignInPage(s => (s.Title, s.ResetText) = ("Welcome", "Lost it?"));
                case "logbook: shorter": return await LogbookSources.SetRetentionAsync(services, current, 30, token => call.ConfirmAsync(ConfirmGroup.Mail, token), Ct);
                case "logbook: longer": return await LogbookSources.SetRetentionAsync(services, current, 700, token => call.ConfirmAsync(ConfirmGroup.Mail, token), Ct);
                case "logbook: later silence warning": return await LogbookSources.SetSilenceAsync(services, current, 10_080, token => call.ConfirmAsync(ConfirmGroup.Mail, token), Ct);
                case "logbook: earlier silence warning": return await LogbookSources.SetSilenceAsync(services, current, 30, token => call.ConfirmAsync(ConfirmGroup.Mail, token), Ct);
                case "gate: who gets in": return await Gate(f => (f.MinGroupId, f.ShowOnStartPage) = (GroupLevels.AnySignedIn, true));
                case "gate: public": return await Gate(f => f.Mode = GateMode.Open);
                case "gate: public path": return await Gate(f => f.PathRules = [new GatePathRule { Prefix = "/feed", Access = GatePathAccess.Public }]);
                case "gate: LAN without sign-in": return await Gate(f => f.Mode = GateMode.Lan);
                case "gate: back to sign-in": return await Gate(f => f.Mode = GateMode.Gate);
                case "gate: LAN list of its own as one network":
                case "gate: wider LAN list where nothing goes by the LAN":
                case "gate: wider LAN list of its own": return await Gate(f => f.LanCidrs = "192.168.8.0/23");
                case "gate: shorter LAN list of its own": return await Gate(f => f.LanCidrs = "192.168.9.0/24");
                case "gate: LAN list of its own in another order": return await Gate(f => f.LanCidrs = "192.168.8.0/24, 192.168.9.0/24");
                case "gate: LAN list of its own, within the gate's": return await Gate(f => f.LanCidrs = "192.168.0.0/25");
                case "gate: LAN list of its own gone": return await Gate(f => f.LanCidrs = "");
                case "import: LAN list of its own gone": return await Import("""{ "host": "app.example.com", "lanNetworks": [] }""");
                case "import: shorter LAN list of its own": return await Import("""{ "host": "app.example.com", "lanNetworks": ["192.168.8.0/24"] }""");
                case "gate: LAN only, now with sign-in": return await Gate(f => f.Mode = GateMode.Gate);
                case "import: LAN only, now with sign-in": return await Import("""{ "host": "app.example.com", "mode": "gate" }""");
                case "gate: path only for the LAN, now with sign-in": return await Gate(f => f.PathRules[0].Access = GatePathAccess.SignIn);
                case "import: path only for the LAN gone": return await Import("""{ "host": "app.example.com", "paths": [] }""");
                case "gate: LAN only, off": return await Gate(f => f.Enabled = false);
                case "gate: stricter, and a path for the LAN": return await Gate(f => (f.Mode, f.PathRules[0].Access) = (GateMode.Gate, GatePathAccess.LanOnly));
                case "gate: public, now with sign-in": return await Gate(f => f.Mode = GateMode.Gate);
                case "gate: public, now LAN only": return await Gate(f => f.Mode = GateMode.LanOnly);
                case "gate: LAN, now with sign-in": return await Gate(f => f.Mode = GateMode.Gate);
                case "import: public, now with sign-in": return await Import("""{ "host": "app.example.com", "mode": "gate" }""");
                case "import: LAN, now with sign-in": return await Import("""{ "host": "app.example.com", "mode": "gate" }""");
                case "gate: LAN list of its own": return await Gate(f => f.LanCidrs = "192.168.9.0/24");
                case "gate: path for the LAN": return await Gate(f => f.PathRules = [new GatePathRule { Prefix = "/feed", Access = GatePathAccess.LanOnly }]);
                case "gate: path with sign-in": return await Gate(f => f.PathRules = [new GatePathRule { Prefix = "/feed", Access = GatePathAccess.SignIn }]);
                case "gate: path's sign-in gone":
                    await PathForSignInAsync(GateMode.Lan);
                    return await Gate(f => f.PathRules = []);
                case "gate: path's sign-in is the app's":
                    await PathForSignInAsync(GateMode.LanOnly);
                    return await Gate(f => f.PathRules[0].Access = GatePathAccess.App);
                case "import: path's sign-in gone":
                    await PathForSignInAsync(GateMode.Lan);
                    return await Import("""{ "host": "app.example.com", "paths": [] }""");
                case "gate: public and another server": return await Gate(f => (f.Mode, f.BackendUrl) = (GateMode.Open, "http://192.168.0.98/"));
                case "import: public": return await Import("""{ "host": "app.example.com", "mode": "open" }""");
                case "tab: the app signs in" or "tab: HomePort signs in again":
                    var appTab = new Tab { Name = "Player", Url = "https://app.example.com/", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User };
                    call.Db.Tabs.Add(appTab);
                    await call.Db.SaveChangesAsync(Ct);
                    await call.Db.GatedApps.ExecuteUpdateAsync(s => s.SetProperty(a => a.TabId, appTab.Id), Ct);
                    return (await AppAddresses.SyncAsync(call.Db, services, current, TimeProvider.System, appTab, new AppAddressRequest { AppSignsIn = change == "tab: the app signs in" }, (group, token) => call.ConfirmAsync(group, token))).Error;
                case "gate: public app back on":
                    await call.Db.GatedApps.ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, false).SetProperty(a => a.Mode, GateMode.Open), Ct);
                    return await Gate(f => f.Enabled = true);
                case "import: public app back on":
                    await call.Db.GatedApps.ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, false).SetProperty(a => a.Mode, GateMode.Open), Ct);
                    return await Import("""{ "host": "app.example.com", "enabled": true }""");
                case "gate: off": return await Gate(f => f.Enabled = false);
                case "gate: less for the app": return await Gate(f => f.CookieAllowList = "");
                case "gate: nothing": return await Gate(_ => { });
                case "gate: more LAN": return await Lan("192.168.0.0/24, 10.1.0.0/24, fd00:1::/64");
                case "gate: wider LAN": return await Lan("192.168.0.0/23, 10.1.0.0/24");
                case "gate: the LAN in halves": return await Lan("192.168.0.0/25, 192.168.0.128/25, 10.1.0.0/24");
                case "gate: less LAN": return await Lan("192.168.0.0/24");
                case "gate: narrower LAN": return await Lan("192.168.0.0/25, 10.1.0.7");
                case "gate: not running": return await Lan("192.168.0.0/24, 10.1.0.0/24", on: false);
                case "import: more LAN": return await ImportLan("192.168.0.0/24", "10.1.0.0/24", "10.2.0.0/24");
                case "import: less LAN": return await ImportLan("192.168.0.0/24");
                case "import: new app": return await Import("""{ "host": "new.example.com", "upstream": "http://192.168.0.30/", "group": "User" }""");
                case "import: server": return await Import("""{ "host": "app.example.com", "upstream": "http://192.168.0.99/" }""");
                case "import: who gets in": return await Import("""{ "host": "app.example.com", "group": "Power User" }""");
                case "tab: app address":
                    var tab = new Tab { Name = "Notes", Url = "http://192.168.0.40:8080/", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User };
                    call.Db.Tabs.Add(tab);
                    await call.Db.SaveChangesAsync(Ct);
                    return (await AppAddresses.SyncAsync(call.Db, services, current, TimeProvider.System, tab, new AppAddressRequest { ConfirmTrust = true }, (group, token) => call.ConfirmAsync(group, token))).Error;
                case "mail: server": return await Mail(m => m.Host = "smtp.example.net");
                case "mail: password": return await Mail(_ => { }, "synthetic-new");
                case "mail: links": return await Mail(m => m.PortalUrl = "https://elsewhere.example.net");
                case "mail: sender address": return await Mail(m => m.FromAddress = "nobody@example.net");
                case "mail: sender": return await Mail(m => m.FromName = "Our home");
                case "mail: no password where none is stored": return await Mail(m => m.FromName = "Our home", "");
                case "mail: nothing": return await Mail(_ => { });
                case "recovery: registration": return await Recovery(s => s.Registration = SelfServiceSettings.RegistrationOpen);
                case "recovery: admins": return await Recovery(s => s.RecoveryForAdmins = true);
                case "recovery: portal": return await Recovery(s => (s.PasswordPortal.Url, s.PasswordPortal.Change) = ("https://ship.example.com", "/password"));
                case "recovery: words": return await Recovery(s => s.RecoveryText = "Ask alice.");
                case "recovery: off": return await Recovery(s => (s.Registration, s.RecoveryEnabled) = (SelfServiceSettings.RegistrationOff, false));
                case "recovery: nothing": return await Recovery(_ => { });
                case "attributes":
                    return await UserAttributesSection.SaveAsync(services, current, TimeProvider.System,
                        [new("keycloak", "Keycloak", false, CanUseGraph: false, new IdentityMapping { DisplayName = "nickname" })], token => call.ConfirmAsync(ConfirmGroup.People, token));
                case "audit: shorter": return await Retention(30);
                case "audit: longer": return await Retention(700);
                case "audit: forever": return await Retention(0);
                case "audit: no longer forever":
                    await store.SaveAsync(AuditSettings.Section, new AuditSettings { RetentionDays = 0 }, Ct);
                    return await Retention(3650);
                case "forward auth: host": return await Forward("one.example.com, two.example.com, three.example.net");
                case "forward auth: page": return await Forward("one.example.com, two.example.com", "https://signin.example.net/");
                case "forward auth: fewer hosts": return await Forward("one.example.com");
                case "alerts: event off": return await Alerts(s => s.NewAdmin = false);
                case "alerts: channel off": return await Alerts(s => s.Email.Enabled = false);
                case "alerts: fewer people": return await Alerts(s => s.Email.UserIds = [current.Id!.Value]);
                case "alerts: more tries": return await Alerts(s => s.FailedSignInCount = 50);
                case "alerts: another webhook": return await Alerts(_ => { }, "https://hooks.example.net/two");
                case "alerts: another signing secret": return await Alerts(_ => { }, signing: "synthetic-other-secret-1234567890");
                case "alerts: another ntfy token": return await Alerts(_ => { }, ntfy: "synthetic-other");
                case "alerts: no ntfy token": return await Alerts(_ => { }, ntfy: "");
                case "alerts: no LAN addresses": return await Alerts(s => s.Webhook.AllowLan = false);
                case "alerts: more": return await Alerts(s => (s.ImportRun, s.FailedSignInCount) = (true, 3));
                case "alerts: nothing": return await Alerts(_ => { });
                case "alerts: the same webhook": return await Alerts(_ => { }, "https://hooks.example.com/one");
                case "alerts: the same signing secret": return await Alerts(_ => { }, signing: "synthetic-signing-secret");
                case "alerts: the same ntfy topic": return await Alerts(_ => { }, topic: "synthetic-topic");
                case "alerts: the same ntfy token": return await Alerts(_ => { }, ntfy: "synthetic-ntfy");
                case "alerts: someone else too":
                    await AlertsAreAsync(s => s.Email.UserIds = [current.Id!.Value]);
                    return await Alerts(s => (s.ImportRun, s.Email.UserIds) = (true, [current.Id!.Value, call.Db.Users.Single(u => u.Username == "bob").Id]));
                case "alerts: channel on":
                    await AlertsAreAsync(s => s.Webhook.Enabled = false);
                    return await Alerts(s => (s.ImportRun, s.Webhook.Enabled) = (true, true));
                case "alerts: another ntfy server": return await Alerts(s => s.Ntfy.Server = "https://ntfy.example.net", ntfy: "synthetic-ntfy", topic: "synthetic-topic");
                case "alerts: ntfy on the LAN": return await Alerts(s => s.Ntfy.AllowLan = true);
                case "alerts: nothing where nothing is stored":
                    await services.GetRequiredService<SecretStore>().RemoveAsync(SecurityAlertSettings.NtfyTokenName, Ct);
                    return await Alerts(_ => { }, ntfy: "");
                case "groups: co-admin by default": return await Default(GroupLevels.CoAdmin);
                case "groups: ordinary by default": return await Default(GroupLevels.PowerUser);
                default: throw new ArgumentOutOfRangeException(nameof(change), change, "Not a change");
            }
        });

    private Task<string> StateAsync() => _factory.QueryAsync(async db => string.Join('\n',
    [
        .. (await db.GatedApps.AsNoTracking().OrderBy(a => a.Id).ToListAsync(Ct)).Select(a => JsonSerializer.Serialize(new { a.Id, a.Host, a.BackendUrl, a.Enabled, a.MinGroupId, a.PassPortalCookies, a.ForwardCookies, a.CookieAllowList, a.SendIdentityHeaders, a.AcceptAnyCertificate, a.HeaderRules, a.Mode, a.LanCidrs, a.PathRules })),
        .. (await db.Settings.AsNoTracking().OrderBy(s => s.Name).ToListAsync(Ct)).Select(s => s.Name + s.Json),
        .. (await db.Secrets.AsNoTracking().Where(s => s.Name != "compat.apiKey").OrderBy(s => s.Name).ToListAsync(Ct)).Select(s => s.Name + s.ProtectedValue),
        "default " + await db.Groups.Where(g => g.IsDefault).Select(g => g.Id).SingleAsync(Ct),
        "tabs " + await db.Tabs.CountAsync(Ct),
    ]));

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body, body.GetType()) };
        if (path.StartsWith("/api/admin/", StringComparison.Ordinal))
        {
            request.Headers.Add("RequestVerificationToken", FormKey().Match(await client.GetStringAsync(new Uri("/account/security", UriKind.Relative), Ct)).Groups[1].Value);
        }

        using var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]* value=\"([^\"]+)\"")]
    private static partial Regex FormKey();
}
