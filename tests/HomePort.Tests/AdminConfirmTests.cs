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
    [InlineData("import: new app")]
    [InlineData("import: server")]
    [InlineData("tab: app address")]
    [InlineData("mail: server")]
    [InlineData("mail: password")]
    [InlineData("mail: links")]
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
    [InlineData("groups: co-admin by default")]
    public async Task These_changes_ask_first(string change)
    {
        var caller = await SetUpAsync();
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
    [InlineData("gate: less for the app")]
    [InlineData("import: who gets in")]
    [InlineData("mail: sender")]
    [InlineData("recovery: words")]
    [InlineData("recovery: off")]
    [InlineData("audit: longer")]
    [InlineData("audit: forever")]
    [InlineData("forward auth: fewer hosts")]
    [InlineData("alerts: more")]
    [InlineData("groups: ordinary by default")]
    public async Task These_changes_next_to_them_do_not(string change)
    {
        var caller = await SetUpAsync();
        var before = await StateAsync();

        Assert.Null(await RunAsync(change, caller));
        Assert.NotEqual(before, await StateAsync());
    }

    // Saving a page as it is asks for nothing.
    [Theory]
    [InlineData("gate: nothing")]
    [InlineData("mail: nothing")]
    [InlineData("recovery: nothing")]
    [InlineData("alerts: nothing")]
    public async Task Saving_something_unchanged_does_not_ask(string change) => Assert.Null(await RunAsync(change, await SetUpAsync()));

    [Fact]
    public async Task One_confirmation_covers_the_next_saves_of_the_same_session()
    {
        var caller = await SetUpAsync();
        Confirmed.Again(_factory.Services, caller);

        Assert.Null(await RunAsync("gate: server", caller));
        Assert.Null(await RunAsync("mail: server", caller));

        await _factory.UpdateAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Id, "another"), Ct));
        Assert.Equal("stepup.needs-2fa", (await RunAsync("audit: shorter", caller with { SessionId = "another" }))?.Code);
    }

    [Fact]
    public async Task Tokens_the_command_line_and_the_first_setup_have_their_own_rules()
    {
        var caller = await SetUpAsync();
        await using var scope = _factory.Services.CreateAsyncScope();

        Assert.NotNull(await AdminCall.ForPage(scope.ServiceProvider, caller).ConfirmAsync(Ct));
        Assert.NotNull(await new AdminCall(scope.ServiceProvider, caller, new AdminVia(AdminVia.Api)).ConfirmAsync(Ct));
        Assert.Null(await AdminCall.ForCommandLine(scope.ServiceProvider).ConfirmAsync(Ct));
        Assert.Null(await new AdminCall(scope.ServiceProvider, caller, AdminVia.SetupToken).ConfirmAsync(Ct));
        Assert.Null(await new AdminCall(scope.ServiceProvider, caller with { IsScopedToken = true }, AdminVia.Token(1, "script"), new HashSet<string>()).ConfirmAsync(Ct));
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
            ("registrationPassword", "synthetic-new"), ("jellyfinURL", "https://media.example.test"), ("somethingHomePortDoesntKnow", "1"),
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
            (gate.ProxyEnabled, gate.Hosts) = (true, ["one.example.com", "two.example.com"]);
            await store.SaveAsync(GateSettings.Section, gate, Ct);
            await store.SaveAsync(MailSettings.Section, new MailSettings { Host = "smtp.example.com", FromAddress = "homeport@example.com" }, Ct);
            await store.SaveAsync(SelfServiceSettings.Section, new SelfServiceSettings { Registration = SelfServiceSettings.RegistrationPassword }, Ct);
            await store.SaveAsync(SecurityAlertSettings.Section, new SecurityAlertSettings
            {
                ImportRun = false,
                Email = new() { Enabled = true, UserIds = [alice.Id, bob.Id] },
                Webhook = new() { Enabled = true, Host = "hooks.example.com" },
            }, Ct);
            db.Secrets.RemoveRange(db.Secrets);
            db.GatedApps.Add(new GatedApp { Host = "app.example.com", BackendUrl = "http://192.168.0.20:8989/", MinGroupId = GroupLevels.User, SendIdentityHeaders = false, ForwardCookies = GateCookieForwarding.OnlyNamed, CookieAllowList = ["lang"] });
            await db.SaveChangesAsync(Ct);
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await secrets.SetAsync(SecurityAlertSettings.WebhookUrlName, "https://hooks.example.com/one", Ct);
        await secrets.SetAsync(SecurityAlertSettings.WebhookSecretName, "synthetic-signing-secret", Ct);
        await secrets.SetAsync(SelfServiceSettings.RegistrationPasswordSecret, "synthetic", Ct);
        await _factory.UpdateAsync(db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = "alices-session", UserId = alice.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(alice.Id, alice.Username, GroupLevels.Admin, "alices-session");
    }

    private Task<User> UserAsync(string name) => _factory.QueryAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Username == name, Ct));

    private Task<AdminError?> RunAsync(string change, CurrentUser caller) =>
        AdminPage.RunAsCallerAsync(_factory.Services.GetRequiredService<IServiceScopeFactory>(), caller, TimeProvider.System, async (services, current) =>
        {
            var call = AdminCall.ForPage(services, current);
            var options = services.GetRequiredService<HomePortOptions>();
            var store = services.GetRequiredService<SettingsStore>();

            async Task<AdminError?> Gate(Action<GateAppForm> edit, bool isNew = false)
            {
                var form = isNew
                    ? new GateAppForm { Host = "new.example.com", BackendUrl = "http://192.168.0.30/" }
                    : GateAdmin.ToForm(await call.Db.GatedApps.AsNoTracking().SingleAsync(Ct), new HashSet<int>(), new HashSet<int>());
                edit(form);
                return await GateAdmin.SaveAppAsync(call.Db, current, TimeProvider.System, options, form, call.ConfirmAsync, services.GetRequiredService<SecretStore>());
            }

            async Task<AdminError?> Import(string app) =>
                (await GateImport.ImportAsync(call.Db, current, TimeProvider.System, options, $$"""{ "format": "homeport-gate/1", "apps": [{{app}}] }""", call.ConfirmAsync)).Error;

            async Task<AdminError?> Mail(Action<MailSettings> edit, string? password = SecretStore.Masked)
            {
                var settings = await store.GetAsync<MailSettings>(MailSettings.Section, Ct);
                edit(settings);
                return await MailAdmin.SaveAsync(services, current, settings, password, call.ConfirmAsync);
            }

            async Task<AdminError?> Recovery(Action<SelfServiceSettings> edit)
            {
                var settings = await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, Ct);
                edit(settings);
                return await SelfServiceAdmin.SaveAsync(services, current, settings, SecretStore.Masked, call.ConfirmAsync);
            }

            async Task<AdminError?> Alerts(Action<SecurityAlertSettings> edit, string? webhook = SecretStore.Masked)
            {
                var settings = await store.GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, Ct);
                edit(settings);
                return await SecurityAlertsAdmin.SaveAsync(services, current, settings, new SecurityAlertSecrets(webhook, SecretStore.Masked, SecretStore.Masked, SecretStore.Masked), call.ConfirmAsync);
            }

            Task<AdminError?> Retention(int days) => AuditRetention.SetDaysAsync(call.Db, current, days, TimeProvider.System, call.ConfirmAsync, Ct);
            Task<AdminError?> Forward(string hosts, string? page = null) =>
                ForwardAuthPage.SaveSettingsAsync(call.Db, current, TimeProvider.System, hosts, page is not null, page, null, call.ConfirmAsync);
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
                case "gate: who gets in": return await Gate(f => (f.MinGroupId, f.ShowOnStartPage) = (GroupLevels.AnySignedIn, true));
                case "gate: off": return await Gate(f => f.Enabled = false);
                case "gate: less for the app": return await Gate(f => f.CookieAllowList = "");
                case "gate: nothing": return await Gate(_ => { });
                case "import: new app": return await Import("""{ "host": "new.example.com", "upstream": "http://192.168.0.30/", "group": "User" }""");
                case "import: server": return await Import("""{ "host": "app.example.com", "upstream": "http://192.168.0.99/" }""");
                case "import: who gets in": return await Import("""{ "host": "app.example.com", "group": "Power User" }""");
                case "tab: app address":
                    var tab = new Tab { Name = "Notes", Url = "http://192.168.0.40:8080/", Type = TabType.NewWindow, SameWindow = true, Enabled = true, GroupId = GroupLevels.User };
                    call.Db.Tabs.Add(tab);
                    await call.Db.SaveChangesAsync(Ct);
                    return (await AppAddresses.SyncAsync(call.Db, services, current, TimeProvider.System, tab, new AppAddressRequest { ConfirmTrust = true }, call.ConfirmAsync)).Error;
                case "mail: server": return await Mail(m => m.Host = "smtp.example.net");
                case "mail: password": return await Mail(_ => { }, "synthetic-new");
                case "mail: links": return await Mail(m => m.PortalUrl = "https://elsewhere.example.net");
                case "mail: sender": return await Mail(m => m.FromName = "Our home");
                case "mail: nothing": return await Mail(_ => { });
                case "recovery: registration": return await Recovery(s => s.Registration = SelfServiceSettings.RegistrationOpen);
                case "recovery: admins": return await Recovery(s => s.RecoveryForAdmins = true);
                case "recovery: portal": return await Recovery(s => (s.PasswordPortal.Url, s.PasswordPortal.Change) = ("https://ship.example.com", "/password"));
                case "recovery: words": return await Recovery(s => s.RecoveryText = "Ask alice.");
                case "recovery: off": return await Recovery(s => (s.Registration, s.RecoveryEnabled) = (SelfServiceSettings.RegistrationOff, false));
                case "recovery: nothing": return await Recovery(_ => { });
                case "attributes":
                    return await UserAttributesSection.SaveAsync(services, current, TimeProvider.System,
                        [new("keycloak", "Keycloak", false, CanUseGraph: false, new IdentityMapping { DisplayName = "nickname" })], call.ConfirmAsync);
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
                case "alerts: more": return await Alerts(s => (s.ImportRun, s.FailedSignInCount) = (true, 3));
                case "alerts: nothing": return await Alerts(_ => { });
                case "groups: co-admin by default": return await Default(GroupLevels.CoAdmin);
                case "groups: ordinary by default": return await Default(GroupLevels.PowerUser);
                default: throw new ArgumentOutOfRangeException(nameof(change), change, "Not a change");
            }
        });

    private Task<string> StateAsync() => _factory.QueryAsync(async db => string.Join('\n',
    [
        .. (await db.GatedApps.AsNoTracking().OrderBy(a => a.Id).ToListAsync(Ct)).Select(a => JsonSerializer.Serialize(new { a.Id, a.Host, a.BackendUrl, a.Enabled, a.MinGroupId, a.PassPortalCookies, a.ForwardCookies, a.CookieAllowList, a.SendIdentityHeaders, a.AcceptAnyCertificate })),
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
