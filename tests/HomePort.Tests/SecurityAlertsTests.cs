using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Components.Admin;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Jellyfin;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// HomePort with a stopped clock whose timers only fire when a test says so (so the watcher only looks when a test
/// calls <see cref="SecurityAlertWatcher.ScanAsync"/>), retries without waiting, and a stand-in for the network that
/// records every webhook and ntfy request. Nothing leaves the test.
/// </summary>
public sealed class SecurityAlertsFixture : IDisposable
{
    public SecurityAlertsFixture() =>
        Factory = new HomePortFactory
        {
            TestServices = services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddSingleton(new SecurityAlertNetwork(_ => new Handler(this)));
                services.AddSingleton(new SecurityAlertRetry([TimeSpan.Zero, TimeSpan.Zero]));
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(Reads));
            },
        };

    internal Oidc.ReadHook Reads { get; } = new();

    internal ManualTimers Clock { get; } = new() { StoppedAt = DateTimeOffset.UtcNow };

    public HomePortFactory Factory { get; }

    public Channel<Captured> Requests { get; } = Channel.CreateUnbounded<Captured>();

    public Func<HttpRequestMessage, HttpStatusCode> Respond { get; set; } = _ => HttpStatusCode.OK;

    /// <summary>While set, requests wait for it before they're answered (a receiver that's slow to answer).</summary>
    public Task? Hold { get; set; }

    /// <summary>The bodies of the requests that waited for <see cref="Hold"/>, as they started waiting.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Held { get; } = new();

    public void Dispose() => Factory.Dispose();

    public sealed record Captured(Uri Uri, IReadOnlyDictionary<string, string> Headers, byte[] Body)
    {
        public string Text => Encoding.UTF8.GetString(Body);
    }

    private sealed class Handler(SecurityAlertsFixture owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            if (owner.Hold is { } hold)
            {
                owner.Held.Enqueue(Encoding.UTF8.GetString(body));
                await hold.WaitAsync(cancellationToken);
            }

            owner.Requests.Writer.TryWrite(new Captured(request.RequestUri!, headers, body));
            return new HttpResponseMessage(owner.Respond(request));
        }
    }
}

/// <summary>Security alerts: each event once with throttling, what the channels send, the outbound guard, and who may change them.</summary>
public sealed class SecurityAlertsTests : IClassFixture<SecurityAlertsFixture>
{
    private const string WebhookUrl = "https://hooks.example.test/homeport";
    private const string WebhookSecret = "synthetic-webhook-secret-0123456789";
    private const string NtfyToken = "synthetic-ntfy-token-abcdef";
    private const string FirefoxOnWindows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:128.0) Gecko/20100101 Firefox/128.0";
    private const string ChromeOnMac = "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    private readonly SecurityAlertsFixture _fixture;

    public SecurityAlertsTests(SecurityAlertsFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => _fixture.Factory;

    private DateTime Now => _fixture.Clock.GetUtcNow().UtcDateTime;

    private SecurityAlertWatcher Watcher => Factory.Services.GetRequiredService<SecurityAlertWatcher>();

    [Fact]
    public async Task A_promotion_by_the_directory_group_mapping_raises_the_new_admin_alert()
    {
        await UseSettingsAsync();
        // Another active Admin, so the mapping may demote the account again.
        await Factory.AddUserAsync("alerts-mapping-keeper", GroupLevels.Admin);
        var user = await Factory.AddUserAsync("alerts-mapped", GroupLevels.User);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).AuthSource = DirectoryIdentity.Provider;
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = MappingIssuer, Subject = user.Username, UserId = user.Id, Linked = Now });
            await db.SaveChangesAsync(Ct);
        });
        await ScanAsync();

        // Promoted and demoted again before the watcher looks: only the audit entries the mapping wrote can tell.
        var settings = new DirectoryGroupSettings { Enabled = true, Mappings = new() { ["HP Admins"] = GroupLevels.Admin }, DefaultGroupId = GroupLevels.User };
        await MapGroupsAsync(user, settings, new LdapGroups([new LdapGroup("CN=HP Admins,OU=Groups,DC=corp,DC=test", ["HP Admins"])]));
        await MapGroupsAsync(user, settings, new LdapGroups([]));

        // The promotion also dropped the local password copy, which its entry names after the group change.
        await Factory.UpdateAsync(async db => Assert.Contains(
            await db.AuditLog.Where(a => a.Action == "user.update").Select(a => a.Detail).ToListAsync(Ct),
            d => d == $"User {user.Id} 'alerts-mapped': group 4 to 0, {DirectoryGroupSync.PasswordCleared}, from {DirectoryGroupSync.AuditSource}"));
        var alert = Assert.Single(await ScanAsync(), a => a.ThrottleKey == $"new-admin:{user.Id}");
        Assert.Equal(SecurityEvent.NewAdmin, alert.Event);
        Assert.Equal("alerts-mapped is now an Admin", alert.Title);
        Assert.Contains("HomePort made the change", alert.Text, StringComparison.Ordinal);
    }

    private Task MapGroupsAsync(User user, DirectoryGroupSettings settings, LdapGroups groups) =>
        Factory.UpdateAsync(async db => Assert.NotNull(await DirectoryGroupSync.ApplyAsync(
            db, settings, user.Id, new HomePort.Web.Users.Identity.IdentityLink(DirectoryIdentity.Provider, MappingIssuer, user.Username), expectedStamp: null,
            DirectoryGroupMapper.Decide(settings, groups), Now, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct)));

    private const string MappingIssuer = "ldaps://dc.corp.test:636/dc=corp,dc=test";

    [Fact]
    public async Task A_new_admin_raises_one_alert_naming_who_did_it_and_a_repeat_waits_for_the_summary()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-promoted", GroupLevels.User);
        await ScanAsync();

        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        var raised = await ScanAsync();

        var alert = Assert.Single(raised, a => a.ThrottleKey == $"new-admin:{user.Id}");
        Assert.Equal(SecurityEvent.NewAdmin, alert.Event);
        Assert.Equal("alerts-promoted is now an Admin", alert.Title);
        Assert.Contains("alerts-actor made the change", alert.Text, StringComparison.Ordinal);

        await SetGroupAsync(user, GroupLevels.User, "alerts-actor");
        await ScanAsync();
        await SetGroupAsync(user, GroupLevels.CoAdmin, "alerts-actor");
        Assert.DoesNotContain(await ScanAsync(), a => a.ThrottleKey == alert.ThrottleKey);

        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        var summary = Assert.Single(await ScanAsync(), a => a.ThrottleKey == alert.ThrottleKey);
        Assert.Equal(1, summary.Count);
        Assert.StartsWith("1 more: ", summary.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repeated_failed_sign_ins_alert_once_per_account_and_per_address_and_lockouts_alert_too()
    {
        await UseSettingsAsync(s => s.FailedSignInCount = 3);
        var user = await Factory.AddUserAsync("alerts-guessed", GroupLevels.User);
        await ScanAsync();

        for (var i = 0; i < 5; i++)
        {
            await AuditAsync("signin.failed", "ip=203.0.113.9", user);
        }

        var account = Assert.Single(await ScanAsync(), a => a.Event == SecurityEvent.FailedSignIns);
        Assert.Equal("5 failed sign-ins for alerts-guessed", account.Title);
        Assert.Equal("203.0.113.9", account.Address);

        // Many accounts (or names that aren't accounts) from one address.
        for (var i = 0; i < 3; i++)
        {
            await AuditAsync("signin.failed", "ip=198.51.100.4", null);
        }

        var spray = Assert.Single(await ScanAsync(), a => a.Event == SecurityEvent.FailedSignIns);
        Assert.Equal("3 failed sign-ins from 198.51.100.4", spray.Title);

        await AuditAsync(AuditAlerts.LockoutAction, "ip=203.0.113.9", user);
        await AuditAsync(AuditAlerts.LockoutAction, "ip=203.0.113.9", user);
        var lockout = Assert.Single(await ScanAsync(), a => a.Event == SecurityEvent.FailedSignIns);
        Assert.Equal("Sign-in locked for alerts-guessed", lockout.Title);
    }

    [Fact]
    public async Task Every_use_of_the_local_account_raises_an_alert_whatever_the_switches_say()
    {
        await UseSettingsAsync(s => s.NewDevice = false);
        var local = await Factory.AddUserAsync("alerts-local-account", GroupLevels.Admin);
        await ScanAsync();

        for (var i = 0; i < 2; i++)
        {
            await AuditAsync(LocalAccount.UsedAction, "method=local-account ip=203.0.113.20", local);
            var used = Assert.Single(await ScanAsync());
            Assert.Contains("alerts-local-account", used.Text, StringComparison.Ordinal);
            Assert.Contains("203.0.113.20", used.Text, StringComparison.Ordinal);
        }

        await AuditAsync(LocalAccount.WrongCodeAction, "ip=203.0.113.20", local);
        Assert.Contains("knows the Local account's password", Assert.Single(await ScanAsync()).Title, StringComparison.Ordinal);

        await UseSettingsAsync(s => (s.NewDevice, s.ProtectionOff) = (false, false));
        // The account goes with its entry, as in the app: one still there would rightly count as a new Admin again.
        await Factory.UpdateAsync(async db =>
        {
            db.Users.Remove(await db.Users.SingleAsync(u => u.Id == local.Id, Ct));
            db.AuditLog.Add(new AuditEntry { Time = Now, Username = "alerts-local-remover", Action = LocalAccount.DeletedAction, Detail = $"User {local.Id} 'alerts-local-account'" });
            await db.SaveChangesAsync(Ct);
        });
        var deleted = Assert.Single(await ScanAsync());
        Assert.Equal("The Local account was deleted", deleted.Title);
        Assert.Contains("alerts-local-account", deleted.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_password_for_the_local_account_on_its_security_page_raises_an_alert_without_the_password()
    {
        const string Old = "Correct-horse-1", New = "Another-horse-2";
        await UseSettingsAsync(s => s.ProtectionOff = false);
        var user = await Factory.AddUserAsync("alerts-rescue", GroupLevels.Admin);
        var other = await Factory.AddUserAsync("alerts-not-rescue", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            foreach (var id in new[] { user.Id, other.Id })
            {
                var row = await db.Users.SingleAsync(u => u.Id == id, Ct);
                row.PasswordHash = HomePort.Web.Users.UserRules.HashPassword(row, Old);
                row.IsLocalAccount = row.DirectorySignInDisabled = id == user.Id;
            }

            await db.SaveChangesAsync(Ct);
        });
        try
        {
            await ScanAsync();
            await ChangePasswordAsync(other, Old, New);
            await ChangePasswordAsync(user, "wrong-horse-3", New);
            Assert.Empty(await ScanAsync());

            await ChangePasswordAsync(user, Old, New);
            var alert = Assert.Single(await ScanAsync());

            Assert.Equal((SecurityEvent.ProtectionOff, true), (alert.Event, alert.Always));
            Assert.Equal("The Local account got a new password", alert.Title);
            Assert.Contains("alerts-rescue", alert.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(Old, alert.Title + alert.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(New, alert.Title + alert.Text, StringComparison.Ordinal);
        }
        finally
        {
            await Factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id || u.Id == other.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsLocalAccount, false), Ct));
        }
    }

    [Fact]
    public async Task New_email_addresses_of_admins_raise_one_alert_for_each_save_or_sync_without_an_address()
    {
        await UseSettingsAsync(s => s.ProtectionOff = false);
        List<int> admins = [];
        foreach (var (name, level) in new[] { ("alerts-mail-a", GroupLevels.Admin), ("alerts-mail-b", GroupLevels.CoAdmin), ("alerts-mail-c", GroupLevels.Admin), ("alerts-mail-user", GroupLevels.User) })
        {
            admins.Add((await Factory.AddUserAsync(name, level)).Id);
        }

        // Other tests here gave Admins an address too: what that held back goes out first.
        await ScanAsync();
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();
        await ChangeEmailsAsync(admins, null, "first");
        // The same addresses in capitals.
        await ChangeEmailsAsync(admins, null, "FIRST");
        var sync = Assert.Single(await ScanAsync());
        Assert.Equal(("New email addresses for 3 admins", 3), (sync.Title, sync.Count));
        Assert.StartsWith("A sync changed the email address of alerts-mail-a, alerts-mail-b, alerts-mail-c.", sync.Text, StringComparison.Ordinal);

        // What the same sync does later waits for its summary, and somebody's own change doesn't.
        await ChangeEmailsAsync(admins[..1], null, "second");
        Assert.Empty(await ScanAsync());
        await ChangeEmailsAsync(admins[..1], new(7, "alerts-mover"), "third");
        var one = Assert.Single(await ScanAsync());
        Assert.Equal("New email address for admin alerts-mail-a", one.Title);
        Assert.StartsWith("alerts-mover changed the email address of alerts-mail-a.", one.Text, StringComparison.Ordinal);
        Assert.True(one.Always);
        Assert.DoesNotContain("@", one.Text + sync.Text, StringComparison.Ordinal);
    }

    private Task ChangeEmailsAsync(List<int> ids, AdminEmailChanges.Actor? by, string at) => Factory.UpdateAsync(async db =>
    {
        db.AccountsChangedBy = by;
        foreach (var user in await db.Users.Where(u => ids.Contains(u.Id)).ToListAsync(Ct))
        {
            user.Email = $"{user.Username}@{at}.example.test";
        }

        await db.SaveChangesAsync(Ct);
    });

    private async Task ChangePasswordAsync(User user, string current, string next)
    {
        var page = new Uri("/account/security", UriKind.Relative);
        using var client = await Factory.SignedInClientAsync(user);
        using var response = await SigninFixture.PostFormAsync(client, SigninFixture.NewIp(), page, await client.GetStringAsync(page, Ct), "password-change",
            ("CurrentPassword", current), ("NewPassword", next), ("ConfirmPassword", next));
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect, response.StatusCode.ToString());
    }

    [Fact]
    public async Task An_admin_signing_in_from_a_new_browser_and_network_raises_one_alert()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-device-admin", GroupLevels.Admin);
        var member = await Factory.AddUserAsync("alerts-device-user", GroupLevels.User);
        await AddSessionAsync(admin, FirefoxOnWindows, "203.0.113.5", Now.AddDays(-3));
        await ScanAsync();

        // The browser and network it used before: nothing new.
        await SignInAsync(admin, FirefoxOnWindows, "203.0.113.77");
        Assert.Empty(await ScanAsync());

        await SignInAsync(admin, ChromeOnMac, "198.51.100.7");
        var alert = Assert.Single(await ScanAsync());
        Assert.Equal(SecurityEvent.NewDevice, alert.Event);
        Assert.Contains("Chrome on macOS · 198.51.100.0/24", alert.Text, StringComparison.Ordinal);

        // Known now; a third device inside the window is recorded but held back.
        await SignInAsync(admin, ChromeOnMac, "198.51.100.8");
        await SignInAsync(admin, FirefoxOnWindows, "192.0.2.50");
        Assert.Empty(await ScanAsync());
        Assert.Equal(3, await ReadDbAsync(db => db.KnownDevices.CountAsync(d => d.UserId == admin.Id, Ct)));

        // Not an Admin: never checked.
        await SignInAsync(member, ChromeOnMac, "192.0.2.99");
        Assert.Empty(await ScanAsync());
    }

    [Fact]
    public async Task Turning_protection_off_raises_one_alert_each()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-2fa-admin", GroupLevels.Admin);
        var member = await Factory.AddUserAsync("alerts-2fa-user", GroupLevels.User);
        await StoreAsync(LdapSettings.Section, new LdapSettings { Hosts = ["ldaps://dc.example.test"], VerifyCertificate = true });
        // A window of its own: other tests weaken the directory's TLS too.
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        await AuditAsync("user.2fa.off", null, admin);
        await AuditAsync("user.2fa.off", null, member);
        await AuditAsync("user.2fa.reset", $"two-factor sign-in turned off for user {admin.Id}", member);
        await AuditAsync(AuditAlerts.ApiKeyAction, "New API key generated", admin);
        await AuditAsync(StepUpAdmin.WeakenAction, "Confirm it's you: off", admin);
        await StoreAsync(LdapSettings.Section, new LdapSettings { Hosts = ["ldaps://dc.example.test"], VerifyCertificate = false });

        var raised = await ScanAsync();

        Assert.All(raised, a => Assert.Equal(SecurityEvent.ProtectionOff, a.Event));
        Assert.Equal(
            ["Two-factor sign-in turned off for admin alerts-2fa-admin", "API key replaced", "Confirming sensitive actions was loosened", "Directory (LDAP): TLS check weakened"],
            raised.Select(a => a.Title));
        Assert.Contains("They turned it off themselves", raised[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_linked_to_an_admin_alerts_and_to_someone_else_doesnt()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-link-admin", GroupLevels.CoAdmin);
        var member = await Factory.AddUserAsync("alerts-link-user", GroupLevels.User);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        await AuditAsync(HomePort.Web.Auth.Oidc.OidcAccounts.LinkAction, "Linked keycloak", admin);
        await AuditAsync(HomePort.Web.Auth.Oidc.OidcAccounts.LinkAction, "Linked keycloak", member);
        // Everybody's first sign-in with SHIP makes one while HomePort follows it.
        await AuditAsync(HomePort.Web.Auth.Oidc.OidcAccounts.LinkAction, "Linked ship " + HomePort.Web.Auth.ShipDirectory.ShipAccountSignIn.ByShipsId, admin);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal("A sign-in was linked to an admin", alert.Title);
        Assert.Contains("alerts-link-admin", alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task New_recovery_codes_alert_for_an_admin_and_not_for_someone_else()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-codes-admin", GroupLevels.Admin);
        var member = await Factory.AddUserAsync("alerts-codes-user", GroupLevels.User);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        foreach (var user in new[] { admin, member })
        {
            await AuditAsync(HomePort.Web.Auth.RecoveryCodes.RenewedAction, HomePort.Web.Admin.AdminAudit.Describe("User", user.Id, user.Username), user);
        }

        Assert.Equal("New recovery codes for admin alerts-codes-admin", Assert.Single(await ScanAsync()).Title);
    }

    [Fact]
    public async Task The_gate_switched_off_alerts_even_when_retention_removed_the_entry_that_turned_it_on()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-gate-admin", GroupLevels.Admin);
        await StoreAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
        await AuditAsync("gate.proxy", "Built-in gate on, 0 LAN network(s)", admin);
        // A window of its own: another test may have switched the gate off just now.
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        // Retention deletes old entries; the next change only says "off".
        await Factory.UpdateAsync(db => db.AuditLog.Where(a => a.Action == "gate.proxy").ExecuteDeleteAsync(Ct));
        await StoreAsync(GateSettings.Section, new GateSettings { ProxyEnabled = false });
        await AuditAsync("gate.proxy", "Built-in gate off, 0 LAN network(s)", admin);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal("Built-in gate switched off", alert.Title);
        Assert.StartsWith("alerts-gate-admin switched the built-in gate off", alert.Text, StringComparison.Ordinal);
        Assert.Empty(await ScanAsync());
    }

    [Fact]
    public async Task An_import_alerts_and_a_switched_off_event_stays_quiet()
    {
        await UseSettingsAsync(s => s.NewAdmin = false);
        // A window of its own: other tests raise import alerts too.
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        await Factory.AddUserAsync("alerts-quiet-admin", GroupLevels.Admin);
        await AuditAsync("import.organizr", "3 users, 4 tabs", null);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal(SecurityEvent.ImportRun, alert.Event);
        Assert.StartsWith("The import command imported", alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plan_a_token_made_alerts_that_an_agent_asked_for_a_change()
    {
        await UseSettingsAsync(s => s.NewAdmin = false);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        await Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = Now, Username = "plan-owner", Action = "plan.create", Detail = "Plan pl_TEST: 1 step(s), Normal risk", Via = "api:12" });
            // One a person made through the API asked for nothing new.
            db.AuditLog.Add(new AuditEntry { Time = Now, Username = "plan-owner", Action = "plan.create", Detail = "Plan pl_TEST2: 1 step(s), Normal risk", Via = "api" });
            await db.SaveChangesAsync(Ct);
        });

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal((SecurityEvent.AgentPlan, "An agent asked for a change"), (alert.Event, alert.Title));
        Assert.Contains("Agent plans", alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switching_an_apps_alerts_off_is_told_even_with_protection_alerts_off()
    {
        await UseSettingsAsync(s => (s.NewAdmin, s.ProtectionOff) = (false, false));
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        await Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = Now, Username = "source-off-owner", Action = SecurityAlertsAdmin.SourceOffAction, Detail = "Switched off rigging alerts" });
            await db.SaveChangesAsync(Ct);
        });

        Assert.Equal("An app's alerts were switched off", Assert.Single(await ScanAsync()).Title);
    }

    [Fact]
    public async Task An_app_made_public_alerts_with_its_host_each_time_and_has_its_own_switch()
    {
        await UseSettingsAsync(s => s.NewAdmin = false);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        var admin = await Factory.AddUserAsync("alerts-public-admin", GroupLevels.Admin);

        await AuditAsync(GateAdmin.PublicAction, "Gated app 3 'tv.example.com': anyone who finds it can reach it without signing in to HomePort", admin);
        // A plan's entry ends with the token that asked; the same app again isn't held back.
        await AuditAsync(GateAdmin.PublicAction, "Gated app 3 'tv.example.com': anyone who finds it can reach it without signing in to HomePort; asked for by token 'x'", admin);
        // Anything that doesn't read as a host isn't repeated.
        await AuditAsync(GateAdmin.PublicAction, "Gated app 4 'hp_secret value': no HomePort sign-in", admin);

        var alerts = await ScanAsync();
        Assert.Equal(3, alerts.Count);
        Assert.All(alerts, alert => Assert.Equal(SecurityEvent.AppPublic, alert.Event));
        Assert.Equal(["An app was made public: tv.example.com", "An app was made public: tv.example.com", "An app was made public: an app"], alerts.Select(a => a.Title));
        Assert.StartsWith("alerts-public-admin made tv.example.com public: HomePort no longer asks people to sign in", alerts[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("hp_secret", string.Concat(alerts.Select(a => a.Text)), StringComparison.Ordinal);

        await UseSettingsAsync(s => (s.NewAdmin, s.AppPublic) = (false, false));
        await AuditAsync(GateAdmin.PublicAction, "Gated app 5 'quiet.example.com': no HomePort sign-in", admin);
        Assert.Empty(await ScanAsync());
    }

    [Fact]
    public async Task Paths_made_public_alert_once_per_save_naming_the_host_and_plain_paths()
    {
        await UseSettingsAsync(s => s.NewAdmin = false);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        var admin = await Factory.AddUserAsync("alerts-paths-admin", GroupLevels.Admin);
        const string Open = "made public, open without signing in to HomePort: ";

        await AuditAsync(GateAdmin.PublicPathsAction, $"Gated app 3 'tv.example.com': 1 path {Open}/api", admin);
        await AuditAsync(GateAdmin.PublicPathsAction, $"Gated app 3 'tv.example.com': 2 paths {Open}/api/v2, /share; asked for by token 'x'", admin);
        await AuditAsync(GateAdmin.PublicPathsAction, $"Gated app 3 'tv.example.com': 5 paths {Open}/a, /b, /c and 2 more", admin);
        // Only counted: none of its paths could be written.
        await AuditAsync(GateAdmin.PublicPathsAction, "Gated app 6 'hooks.example.com': 1 path made public, open without signing in to HomePort", admin);
        // A path that doesn't read as a plain one isn't repeated.
        await AuditAsync(GateAdmin.PublicPathsAction, GateAdmin.PathsDetail(new GatedApp { Id = 4, Host = "nas.example.com", BackendUrl = "http://192.168.1.4" }, ["/<b>hp_secret</b>", "/x"], GateAdmin.MadePublic), admin);
        // Nor one holding the list's own separators, which the detail quotes: the alert counts instead of naming a wrong path.
        await AuditAsync(GateAdmin.PublicPathsAction, GateAdmin.PathsDetail(new GatedApp { Id = 8, Host = "odd.example.com", BackendUrl = "http://192.168.1.8" }, ["/status and 2 more"], GateAdmin.MadePublic), admin);
        await AuditAsync(GateAdmin.PublicPathsAction, GateAdmin.PathsDetail(new GatedApp { Id = 8, Host = "odd.example.com", BackendUrl = "http://192.168.1.8" }, ["/api, /share"], GateAdmin.MadePublic), admin);

        var alerts = await ScanAsync();
        Assert.All(alerts, alert => Assert.Equal(SecurityEvent.AppPublic, alert.Event));
        Assert.Equal(
            [
                "A path on tv.example.com was made public: /api", "Paths on tv.example.com were made public: /api/v2, /share",
                "Paths on tv.example.com were made public: /a, /b, /c and 2 more", "A path on hooks.example.com was made public", "Paths on nas.example.com were made public",
                "A path on odd.example.com was made public", "A path on odd.example.com was made public",
            ],
            alerts.Select(a => a.Title));
        Assert.StartsWith("alerts-paths-admin made /api on tv.example.com public: HomePort no longer asks people to sign in before they reach it.", alerts[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("alerts-paths-admin made 2 paths on nas.example.com public", alerts[4].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("hp_secret", string.Concat(alerts.Select(a => a.Title + a.Text)), StringComparison.Ordinal);

        // One that can't be read, as it isn't HomePort's own words or was cut short: there may be more.
        await AuditAsync(GateAdmin.PublicPathsAction, $"Gated app 4 'nas.example.com': 2 paths {Open}/<b>hp_secret</b>, /x", admin);
        await AuditAsync(GateAdmin.PublicPathsAction, $"Gated app 4 'nas.example.com': 1 path {Open}/x; 1 path may now open with", admin);
        await AuditAsync(GateAdmin.MaybePublicPathsAction, $"Gated app 4 'nas.example.com': 1 path may now open without signing in to HomePort: /x and", admin);
        alerts = await ScanAsync();
        Assert.Equal(["Paths on nas.example.com were made public; more may be open now", "A path on nas.example.com was made public; more may be open now", "A path on nas.example.com may now open without signing in"], alerts.Select(a => a.Title));
        Assert.All(alerts, alert => Assert.Contains("there may be more", alert.Text, StringComparison.Ordinal));
        Assert.DoesNotContain("hp_secret", string.Concat(alerts.Select(a => a.Title + a.Text)), StringComparison.Ordinal);

        await UseSettingsAsync(s => (s.NewAdmin, s.AppPublic) = (false, false));
        await AuditAsync(GateAdmin.PublicPathsAction, $"Gated app 5 'quiet.example.com': 1 path {Open}/api", admin);
        Assert.Empty(await ScanAsync());
    }

    [Fact]
    public async Task Saving_rules_that_open_a_path_alerts_and_one_that_opens_only_on_the_lan_is_just_noted()
    {
        await UseSettingsAsync(s => s.NewAdmin = false);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        var admin = await Factory.AddUserAsync("alerts-capitals-admin", GroupLevels.Admin);
        async Task<List<string>> SaveAsync(string host, GateMode mode, params (string Prefix, GatePathAccess Access)[] rules)
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var app = await db.GatedApps.AsNoTracking().SingleOrDefaultAsync(a => a.Host == host, Ct);
            var form = app is null ? new GateAppForm { Host = host, BackendUrl = "http://192.168.1.30:80" } : GateAdmin.ToForm(app, new HashSet<int>(), new HashSet<int>());
            (form.Mode, form.PathRules) = (mode, [.. rules.Select(rule => new GatePathRule { Prefix = rule.Prefix, Access = rule.Access })]);
            Assert.Null(await AdminWrite.RunAsync(db, () => GateAdmin.SaveAppAsync(
                db, new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null), _fixture.Clock, scope.ServiceProvider.GetRequiredService<HomePortOptions>(), form, Confirmed.Done), Ct));
            return [.. (await ScanAsync()).Select(alert => alert.Title)];
        }

        Assert.Equal(["A path on feed.example.com was made public: /apiFeed"], await SaveAsync("feed.example.com", GateMode.Gate, ("/apiFeed", GatePathAccess.Public), ("/apifeed/admin", GatePathAccess.SignIn)));
        Assert.Equal(["A path on feed.example.com was made public: /apiFeed/admin"], await SaveAsync("feed.example.com", GateMode.Gate, ("/apiFeed", GatePathAccess.Public)));

        Assert.Empty(await SaveAsync("home.example.com", GateMode.Lan, ("/admin", GatePathAccess.SignIn)));
        Assert.Empty(await SaveAsync("home.example.com", GateMode.Lan));
        Assert.EndsWith(": 1 path now open on the LAN without signing in to HomePort: /admin",
            await Factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == GateAdmin.LanPathsAction).Select(a => a.Detail).SingleAsync(Ct)), StringComparison.Ordinal);
        // Open at home already, and now to anyone.
        Assert.Equal(["A path on home.example.com was made public: /admin"], await SaveAsync("home.example.com", GateMode.Lan, ("/admin", GatePathAccess.Public)));

        await AuditAsync(GateAdmin.MaybePublicPathsAction, GateAdmin.PathsDetail(new GatedApp { Id = 9, Host = "maybe.example.com", BackendUrl = "http://192.168.1.9" }, ["/a", "/b"], GateAdmin.MayOpen), admin);
        var alert = Assert.Single(await ScanAsync());
        Assert.Equal("Paths on maybe.example.com may now open without signing in: /a, /b", alert.Title);
        Assert.Contains("can't tell whether", alert.Text, StringComparison.Ordinal);

        // Both in one save: one alert, which keeps them apart.
        await SaveAsync("both.example.com", GateMode.Open, ("/A", GatePathAccess.SignIn), ("/a/b", GatePathAccess.SignIn), ("/A/b/c", GatePathAccess.Public));
        Assert.Equal(["A path on both.example.com was made public: /a/b/c; more may be open now"],
            await SaveAsync("both.example.com", GateMode.Open, ("/A", GatePathAccess.SignIn), ("/A/b/c", GatePathAccess.Public)));
    }

    [Theory]
    [InlineData("/z", "/a,/b", "A path on two.example.com was made public: /z", "made /z on", "too: /a, /b. ")]
    [InlineData("/a,/b,/c,/d", "/e,/f,/g,/h,/i", "Paths on two.example.com were made public: /a, /b, /c and 1 more", "made /a, /b, /c and 1 more on", "too: /e, /f, /g and 2 more. ")]
    // Quoted in the log, so only counted here.
    [InlineData("/two words", "/a", "A path on two.example.com was made public", "made a path on", "too: /a. ")]
    [InlineData("/z", "/two words,/a", "A path on two.example.com was made public: /z", "made /z on", "too: 2 paths. ")]
    // Quotes inside a path, odd and even, in either half.
    [InlineData("/two\"words", "/a", "A path on two.example.com was made public", "made a path on", "too: /a. ")]
    [InlineData("/two\"wo\"rds", "/a", "A path on two.example.com was made public", "made a path on", "too: /a. ")]
    [InlineData("/z", "/two\"words", "A path on two.example.com was made public: /z", "made /z on", "too: a path. ")]
    [InlineData("/z", "/two\"wo\"rds", "A path on two.example.com was made public: /z", "made /z on", "too: a path. ")]
    // A secret in one list only.
    [InlineData("/token=hunter2", "/a", "A path on two.example.com was made public", "made a path on", "too: /a. ")]
    [InlineData("/z", "/token=hunter2", "A path on two.example.com was made public: /z", "made /z on", "too: a path. ")]
    // Nothing inside a path reads as the second half.
    [InlineData("/q; 7 paths may now open without signing in to HomePort: /wrong", "", "A path on two.example.com was made public", "made a path on", null)]
    public async Task An_alert_keeps_what_opened_and_what_may_have_apart(string opened, string may, string title, string sure, string? unsure)
    {
        await UseSettingsAsync(s => s.NewAdmin = false);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        var admin = await Factory.AddUserAsync("alerts-both-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var app = new GatedApp { Id = 10, Host = "two.example.com", BackendUrl = "http://192.168.1.10" };
        await AuditAsync(GateAdmin.PublicPathsAction, GateAdmin.PathsDetail(app, opened.Split(','), GateAdmin.MadePublic) +
            GateAdmin.AndMaybe(may.Split(',', StringSplitOptions.RemoveEmptyEntries), GateAdmin.MayOpen) + "; asked for by token 'x'", admin);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal(title + (unsure is null ? null : "; more may be open now"), alert.Title);
        Assert.Contains(sure + " two.example.com public", alert.Text, StringComparison.Ordinal);
        Assert.Equal(unsure is not null, alert.Text.Contains("This may be open now " + (unsure ?? "too"), StringComparison.Ordinal));
        Assert.DoesNotContain("hunter2", alert.Title + alert.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/wrong", alert.Title + alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_credential_reminder_raises_one_alert_naming_it_and_saying_how_to_renew_it()
    {
        await UseSettingsAsync();
        await ScanAsync();

        await AuditAsync(HomePort.Web.Health.CredentialReminders.Action, "The email (SMTP) password unchanged since 2025-01-02", null);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal(SecurityEvent.CredentialDue, alert.Event);
        Assert.StartsWith("The email (SMTP) password unchanged since 2025-01-02. Make a new one", alert.Text, StringComparison.Ordinal);
        Assert.Empty(await ScanAsync());

        // A token's name was typed by someone, so it stays in HomePort: the alert gives only the date.
        await AuditAsync(HomePort.Web.Health.CredentialReminders.Action, "API token \"Hunter2 backup\" expires on 2030-01-01", null);
        var token = Assert.Single(await ScanAsync());
        Assert.StartsWith("An API token expires on 2030-01-01. ", token.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hunter2", token.Text, StringComparison.Ordinal);

        await UseSettingsAsync(s => s.CredentialDue = false);
        await AuditAsync(HomePort.Web.Health.CredentialReminders.Action, "API token \"backup\" expires on 2030-02-01", null);
        Assert.Empty(await ScanAsync());
    }

    /// <summary>Nobody stopped it, so there's only what the last look saved.</summary>
    [Fact]
    public async Task After_a_crash_a_tokens_changes_are_still_counted_together()
    {
        await UseSettingsAsync();
        await ScanAsync();
        Task ChangeAsync(int field) => Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = Now, Username = "token-owner", Action = Web.Auth.SignInChanges.ByTokenAction, Detail = $"API token 77 'x': sign-in field{field} (in use:)", Via = "api:77" });
            await db.SaveChangesAsync(Ct);
        });
        for (var field = 0; field < 7; field++)
        {
            await ChangeAsync(field);
            Assert.Single(await ScanAsync());
        }

        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle());
        await ChangeAsync(7);

        Assert.Empty(await restarted.ScanAsync(Ct));
    }

    [Fact]
    public async Task A_restart_carries_on_from_where_the_last_look_stopped()
    {
        await UseSettingsAsync();
        await ScanAsync();
        // A shutdown saves where it got to; an import then runs while HomePort is stopped.
        await Watcher.StopAsync(Ct);
        await AuditAsync("import.organizr", "1 users", null);

        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle());

        Assert.Equal(SecurityEvent.ImportRun, Assert.Single(await restarted.ScanAsync(Ct)).Event);
        Assert.Empty(await restarted.ScanAsync(Ct));
    }

    [Fact]
    public async Task The_webhook_body_is_signed_and_no_channel_carries_a_secret()
    {
        await UseSettingsAsync(s =>
        {
            s.FailedSignInCount = 2;
            s.Webhook = new() { Enabled = true, Host = "hooks.example.test" };
            s.Ntfy = new() { Enabled = true, Server = "https://ntfy.example.test" };
        });
        await SetSecretAsync(SecurityAlertSettings.WebhookUrlName, WebhookUrl);
        await SetSecretAsync(SecurityAlertSettings.WebhookSecretName, WebhookSecret);
        await SetSecretAsync(SecurityAlertSettings.NtfyTopicName, "homeport-alerts");
        await SetSecretAsync(SecurityAlertSettings.NtfyTokenName, NtfyToken);
        // A name that reads like a secret is masked, like everything else that could be one.
        var user = await Factory.AddUserAsync("alerts-password=Hunter2synthetic", GroupLevels.User);
        await ScanAsync();

        await AuditAsync("signin.failed", "ip=203.0.113.21", user);
        await AuditAsync("signin.failed", "ip=203.0.113.21", user);
        var alert = Assert.Single(await ScanAsync());

        // Each channel has its own line, so either can be first.
        bool IsWebhook(SecurityAlertsFixture.Captured r) => r.Uri.Host == "hooks.example.test" && r.Text.Contains(alert.Id.ToString(), StringComparison.Ordinal);
        bool IsNtfy(SecurityAlertsFixture.Captured r) => r.Uri.Host == "ntfy.example.test" && r.Text.Contains("homeport-alerts", StringComparison.Ordinal);
        var one = await NextRequestAsync(r => IsWebhook(r) || IsNtfy(r));
        var other = await NextRequestAsync(IsWebhook(one) ? IsNtfy : IsWebhook);
        var (webhook, ntfy) = IsWebhook(one) ? (one, other) : (other, one);

        var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), webhook.Body));
        Assert.Equal(expected, webhook.Headers[SecurityAlertPayload.SignatureHeader]);
        Assert.Equal("failed-signins", webhook.Headers[SecurityAlertPayload.EventHeader]);
        using var json = JsonDocument.Parse(webhook.Body);
        Assert.Equal("alerts-password=***", json.RootElement.GetProperty("account").GetString());
        Assert.Equal("Bearer " + NtfyToken, ntfy.Headers["Authorization"]);
        foreach (var body in new[] { webhook.Text, ntfy.Text })
        {
            Assert.DoesNotContain(WebhookSecret, body, StringComparison.Ordinal);
            Assert.DoesNotContain(NtfyToken, body, StringComparison.Ordinal);
            Assert.DoesNotContain("Hunter2synthetic", body, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Hunter2synthetic", SecurityAlertPayload.EmailBody(alert, new Uri("https://home.example.test/")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_try_that_ran_out_of_memory_is_a_failed_one()
    {
        await UseWebhookAsync();
        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Memory check alert", "Synthetic", Now, "webhook-memory-check");
        var tries = 0;
        _fixture.Respond = request => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains(alert.Id.ToString(), StringComparison.Ordinal) &&
            Interlocked.Increment(ref tries) == 1 ? throw new InsufficientMemoryException() : HttpStatusCode.OK;
        try
        {
            await DeliverWithOwnSenderAsync(alert);
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
        }

        var delivery = await ReadDbAsync(db => db.SecurityAlertDeliveries.SingleAsync(d => d.AlertId == alert.Id, Ct));
        Assert.Equal((true, 2), (delivery.Delivered, delivery.Attempts));
    }

    [Fact]
    public async Task A_failing_webhook_is_retried_then_audited_without_the_payload()
    {
        await UseWebhookAsync();
        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Retry check alert", "Synthetic text for the retry check", Now, "retry-check");
        const string audited = "Webhook, import alert: HTTP 503 after 3 attempt(s)";
        var auditedBefore = (await EntriesAsync(SecurityAlertSender.FailedAction)).Count(e => e.Detail == audited);
        // Only this alert fails: anything else still on its way is answered as usual.
        _fixture.Respond = request => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains(alert.Id.ToString(), StringComparison.Ordinal)
            ? HttpStatusCode.ServiceUnavailable
            : HttpStatusCode.OK;
        try
        {
            await DeliverWithOwnSenderAsync(alert);
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await NextRequestAsync(r => r.Text.Contains(alert.Id.ToString(), StringComparison.Ordinal));
        }

        var delivery = await ReadDbAsync(db => db.SecurityAlertDeliveries.SingleAsync(d => d.AlertId == alert.Id, Ct));
        Assert.False(delivery.Delivered);
        Assert.Equal(3, delivery.Attempts);
        var failures = await EntriesAsync(SecurityAlertSender.FailedAction);
        Assert.Equal(auditedBefore + 1, failures.Count(e => e.Detail == audited));
        Assert.DoesNotContain(failures, e => e.Detail!.Contains("Synthetic text", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("8.8.8.8", false, true)]
    [InlineData("192.168.1.20", false, false)]
    [InlineData("192.168.1.20", true, true)]
    [InlineData("10.1.2.3", false, false)]
    [InlineData("fd00::1", false, false)]
    [InlineData("127.0.0.1", true, false)]
    [InlineData("::1", true, false)]
    [InlineData("169.254.169.254", true, false)]
    [InlineData("::ffff:169.254.169.254", true, false)]
    [InlineData("fe80::1", true, false)]
    [InlineData("100.100.100.200", true, false)]
    public void The_outbound_guard_refuses_this_computer_link_local_and_metadata_and_the_LAN_unless_allowed(string address, bool allowLan, bool allowed) =>
        Assert.Equal(allowed, SecurityAlertNetwork.IsAllowed(IPAddress.Parse(address), allowLan));

    [Fact]
    public async Task Refused_addresses_are_never_dialled_and_only_https_is_saved()
    {
        Assert.NotNull(SecurityAlertNetwork.Problem("http://hooks.example.test/in", "webhook address", allowLan: false));
        Assert.NotNull(SecurityAlertNetwork.Problem("https://user:pass@hooks.example.test/in", "webhook address", allowLan: false));
        Assert.NotNull(SecurityAlertNetwork.Problem("https://localhost/in", "webhook address", allowLan: true));
        Assert.NotNull(SecurityAlertNetwork.Problem("https://169.254.169.254/latest", "webhook address", allowLan: true));
        Assert.Contains("Allow LAN", SecurityAlertNetwork.Problem("https://192.168.1.5/in", "webhook address", allowLan: false), StringComparison.Ordinal);
        Assert.Null(SecurityAlertNetwork.Problem("https://192.168.1.5/in", "webhook address", allowLan: true));

        // The real handler checks the address it would dial, so a name that resolves somewhere refused fails the same way.
        foreach (var (url, allowLan) in new[] { ("https://127.0.0.1:9/", true), ("https://[::ffff:169.254.169.254]/", true), ("https://10.0.0.1:9/", false) })
        {
            using var client = new HttpClient(SecurityAlertNetwork.Default.CreateHandler(allowLan));
            var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync(new Uri(url), new StringContent("{}"), Ct));
            Assert.True(SecurityAlertNetwork.IsBlockedAddress(exception), url);
        }

        await UseSettingsAsync();
        var admin = await SignedInAdminAsync("alerts-guard-admin", GroupLevels.Admin);
        var error = await SaveAsync(admin, s => s.Webhook = new() { Enabled = true }, new("https://10.0.0.7/hook", WebhookSecret, null, null));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error!.Status);
        Assert.Null(await SaveAsync(admin, s => s.Webhook = new() { Enabled = true, AllowLan = true }, new("https://10.0.0.7/hook", WebhookSecret, null, null)));
        // A kept address is checked again: turning "Allow LAN addresses" off is refused while it points at the LAN.
        Assert.Contains("Allow LAN", (await SaveAsync(admin, s => s.Webhook = new() { Enabled = true }, Kept))!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_admins_open_the_page_change_the_settings_or_send_tests()
    {
        await UseSettingsAsync();
        var coAdmin = await SignedInAdminAsync("alerts-coadmin", GroupLevels.CoAdmin);
        var admin = await SignedInAdminAsync("alerts-admin", GroupLevels.Admin);

        var refused = await SaveAsync(coAdmin, s => s.NewAdmin = false, Kept);
        Assert.Equal(StatusCodes.Status403Forbidden, refused!.Status);
        Assert.Equal((false, SecurityAlertsAdmin.AdminOnly), await SecurityAlertsAdmin.SendTestAsync(Scopes, coAdmin, AlertChannel.Webhook, Ct));
        Assert.True((await ReadSettingsAsync()).NewAdmin);
        using (var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("alerts-page-coadmin", GroupLevels.CoAdmin)))
        using (var page = await client.GetAsync(new Uri("/admin/security-alerts", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);
        }

        // An admin saves (the secret write-only), and the webhook's test goes out at once and is listed and audited.
        Assert.Equal(SecurityAlertsAdmin.NeedsSecret, (await SaveAsync(admin, s => s.Webhook = new() { Enabled = true }, new(WebhookUrl, string.Empty, null, null)))!.Message);
        Assert.Null(await SaveAsync(admin, s => s.Webhook = new() { Enabled = true }, new(WebhookUrl, WebhookSecret, null, null)));
        Assert.Null(await SaveAsync(admin, s => s.Webhook = new() { Enabled = true }, Kept));
        var (sent, message) = await SecurityAlertsAdmin.SendTestAsync(Scopes, admin, AlertChannel.Webhook, Ct);
        Assert.True(sent, message);
        var test = await NextRequestAsync(r => r.Text.Contains("\"event\":\"test\"", StringComparison.Ordinal));
        Assert.Equal("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), test.Body)), test.Headers[SecurityAlertPayload.SignatureHeader]);
        Assert.Contains(await EntriesAsync("alerts.test"), e => e.UserId == admin.Id && e.Detail == "Webhook: HTTP 200");
        Assert.Contains(await EntriesAsync("alerts.settings"), e => e.UserId == admin.Id && !e.Detail!.Contains(WebhookSecret, StringComparison.Ordinal));
    }

    [Fact]
    public void The_status_says_whether_the_saved_alerts_reach_anyone()
    {
        static SecurityAlertStatus Status(Action<SecurityAlertSettings> change, bool secret = true, int recipients = 1, bool? webhookLast = null, bool? ntfyLast = null)
        {
            var settings = new SecurityAlertSettings();
            change(settings);
            return SecurityAlertStatus.From(settings, mailConfigured: true, emailRecipients: recipients, hasWebhookUrl: true, hasWebhookSecret: secret, hasNtfyTopic: true,
                channel => channel == AlertChannel.Webhook ? webhookLast : channel == AlertChannel.Ntfy ? ntfyLast : null);
        }

        var fresh = Status(_ => { });
        Assert.Equal("Not delivering: turn on email, a webhook or ntfy", fresh.Summary);
        Assert.Equal((AdminStatus.NeedsSetup, false, "13 of 13 alerts on"), (fresh.Status, fresh.Delivering, fresh.EventsText));

        Assert.Equal("Not delivering: webhook needs setup", Status(s => s.Webhook.Enabled = true, secret: false).Summary);
        // Chosen admins who can't get it (demoted, disabled, locked, no address) don't count.
        Assert.Equal("Not delivering: email needs setup", Status(s => (s.Email.Enabled, s.Email.UserIds) = (true, [1, 2]), recipients: 0).Summary);

        var mixed = Status(s => (s.Webhook.Enabled, s.Ntfy.Enabled) = (true, true), webhookLast: false, ntfyLast: true);
        Assert.Equal("Delivering to ntfy · webhook has a problem", mixed.Summary);
        Assert.Equal((AdminStatus.NeedsSetup, true, AdminStatus.Problem), (mixed.Status, mixed.Delivering, mixed[AlertChannel.Webhook].Status));

        var working = Status(s =>
        {
            (s.Email.Enabled, s.Ntfy.Enabled) = (true, true);
            s.Email.UserIds = [1];
        }, ntfyLast: true);
        Assert.Equal("Delivering to ntfy · email not tried yet", working.Summary);
        Assert.Equal((AdminStatus.Ok, null, AdminStatus.Ok), (working.Status, working[AlertChannel.Email].Shown, working[AlertChannel.Ntfy].Shown));

        // Set up, but nothing went through anything yet: nobody knows whether it works, so it isn't called OK.
        var untried = Status(s => (s.Webhook.Enabled, s.Ntfy.Enabled) = (true, true));
        Assert.Equal((null, true, "Webhook and ntfy not tried yet"), (untried.Status, untried.Delivering, untried.Summary));
        var half = Status(s => (s.Webhook.Enabled, s.Ntfy.Enabled) = (true, true), secret: false);
        Assert.Equal((AdminStatus.NeedsSetup, "Ntfy not tried yet · webhook needs setup"), (half.Status, half.Summary));

        var quiet = Status(s => (s.NewAdmin, s.FailedSignIns, s.NewDevice, s.ProtectionOff, s.ImportRun, s.BackupRestore, s.AgentPlan, s.AppPublic, s.CredentialDue, s.AlertsFromRigging, s.AlertsFromShip, s.TrustedChange, s.Certificate, s.Ntfy.Enabled) =
            (false, false, false, false, false, false, false, false, false, false, false, false, false, true));
        Assert.Equal((AdminStatus.Off, false, "Off: no alerts are switched on"), (quiet.Status, quiet.Delivering, quiet.Summary));
    }

    [Fact]
    public async Task A_channels_latest_alert_failed_if_it_failed_for_any_recipient()
    {
        // Channels of their own, so the other tests' deliveries don't count.
        const string email = "email-status-test";
        const string legacy = "email-status-old";
        var alert = Guid.NewGuid();
        await Factory.UpdateAsync(db =>
        {
            SecurityAlertDelivery Row(string channel, Guid? id, int minute, bool delivered, string target) => new()
            {
                Time = Now.AddMinutes(minute), Event = "test", Title = "Test alert", Channel = channel, Delivered = delivered, AlertId = id, Target = target,
            };

            db.SecurityAlertDeliveries.AddRange(
                Row(email, Guid.NewGuid(), 0, false, "email:1"),
                Row(email, alert, 1, false, "email:1"),
                Row(email, alert, 2, true, "email:2"),
                Row(legacy, null, 3, false, "email:1"),
                Row(legacy, null, 3, true, "email:2"));
            return db.SaveChangesAsync(Ct);
        });

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        HashSet<Guid> none = [];
        Assert.False(await SecurityAlertStatus.LastDeliveredAsync(db, email, none, Ct));
        Assert.False(await SecurityAlertStatus.LastDeliveredAsync(db, legacy, none, Ct));
        Assert.Null(await SecurityAlertStatus.LastDeliveredAsync(db, "email-status-none", none, Ct));

        // A newer alert that reached one admin while another is still being tried says nothing yet: the one before decides.
        var sending = Guid.NewGuid();
        await Factory.UpdateAsync(db =>
        {
            db.SecurityAlertDeliveries.Add(new() { Time = Now.AddMinutes(4), Event = "test", Title = "Test alert", Channel = email, Delivered = true, AlertId = sending, Target = "email:2" });
            return db.SaveChangesAsync(Ct);
        });
        Assert.False(await SecurityAlertStatus.LastDeliveredAsync(db, email, new HashSet<Guid> { sending }, Ct));
        Assert.True(await SecurityAlertStatus.LastDeliveredAsync(db, email, none, Ct));
    }

    [Fact]
    public async Task A_secret_that_cant_be_decrypted_doesnt_count_as_set_up()
    {
        await UseSettingsAsync(s => (s.Webhook.Enabled, s.Ntfy.Enabled) = (true, true));
        await SetSecretAsync(SecurityAlertSettings.WebhookUrlName, WebhookUrl);
        await SetSecretAsync(SecurityAlertSettings.WebhookSecretName, WebhookSecret);
        await SetSecretAsync(SecurityAlertSettings.NtfyTopicName, "synthetic_topic_status_0123");
        // Written with keys that were lost since: still stored, no longer readable.
        await Factory.UpdateAsync(async db =>
        {
            (await db.Secrets.SingleAsync(s => s.Name == SecurityAlertSettings.WebhookSecretName, Ct)).ProtectedValue = "CfDJ8-synthetic-unreadable";
            await db.SaveChangesAsync(Ct);
        });

        try
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var status = await SecurityAlertStatus.LoadAsync(scope.ServiceProvider, Ct);
            Assert.True(await scope.ServiceProvider.GetRequiredService<SecretStore>().ExistsAsync(SecurityAlertSettings.WebhookSecretName, Ct));
            Assert.Equal(AdminStatus.NeedsSetup, status[AlertChannel.Webhook].Status);
            Assert.NotEqual(AdminStatus.NeedsSetup, status[AlertChannel.Ntfy].Status);
        }
        finally
        {
            await SetSecretAsync(SecurityAlertSettings.WebhookSecretName, WebhookSecret);
        }
    }

    [Fact]
    public async Task A_pasted_signing_secret_and_token_are_checked_and_stored_without_the_spaces_around_them()
    {
        await UseSettingsAsync();
        var admin = await SignedInAdminAsync("alerts-paste-admin", GroupLevels.Admin);
        Assert.Null(await SaveAsync(admin, s => (s.Webhook.Enabled, s.Ntfy.Enabled) = (true, true), new(WebhookUrl, $" {WebhookSecret}\n", "synthetic_topic_kept_0123", $"{NtfyToken} ")));
        Assert.Equal((WebhookSecret, NtfyToken), (await GetSecretAsync(SecurityAlertSettings.WebhookSecretName), await GetSecretAsync(SecurityAlertSettings.NtfyTokenName)));

        // Too short without the spaces, and nothing but spaces is no secret at all.
        Assert.NotNull(await SaveAsync(admin, s => s.Webhook.Enabled = true, new(SecretStore.Masked, "short".PadRight(40), SecretStore.Masked, SecretStore.Masked)));
        Assert.NotNull(await SaveAsync(admin, s => s.Webhook.Enabled = true, new(SecretStore.Masked, new string(' ', 40), SecretStore.Masked, SecretStore.Masked)));
        Assert.Equal(WebhookSecret, await GetSecretAsync(SecurityAlertSettings.WebhookSecretName));
    }

    [Fact]
    public async Task The_page_says_when_a_stored_secret_has_spaces_around_it_without_showing_it()
    {
        await UseWebhookAsync();
        using var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("alerts-page-spaces", GroupLevels.Admin));
        const string Hint = "has a space at its start or end";
        Assert.DoesNotContain(Hint, await client.GetStringAsync(new Uri("/admin/security-alerts", UriKind.Relative), Ct), StringComparison.Ordinal);

        await SetSecretAsync(SecurityAlertSettings.WebhookSecretName, WebhookSecret + " ");
        var html = await client.GetStringAsync(new Uri("/admin/security-alerts", UriKind.Relative), Ct);
        Assert.Contains(Hint, html, StringComparison.Ordinal);
        Assert.DoesNotContain(WebhookSecret, html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_channel_that_is_off_keeps_its_saved_secrets_and_server_whatever_was_typed()
    {
        await UseSettingsAsync();
        var admin = await SignedInAdminAsync("alerts-off-admin", GroupLevels.Admin);
        var recipient = await Factory.AddUserAsync("alerts-off-recipient", GroupLevels.Admin);
        Assert.Null(await SaveAsync(admin, s =>
        {
            (s.Email.Enabled, s.Webhook.Enabled, s.Ntfy.Enabled) = (true, true, true);
            s.Email.UserIds = [admin.Id!.Value, recipient.Id];
        }, new(WebhookUrl, WebhookSecret, "synthetic_topic_kept_0123", string.Empty)));
        // Demoted since: a save with email off leaves the chosen admins as they were, unfiltered.
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == recipient.Id, Ct)).GroupId = GroupLevels.User;
            await db.SaveChangesAsync(Ct);
        });

        // Both switched off with typed edits that wouldn't pass (a short secret) or would quietly replace what's stored.
        Assert.Null(await SaveAsync(admin, s => s.Ntfy.Server = "https://ntfy.other.example.test", new(string.Empty, "short", "synthetic_topic_new_0123", NtfyToken)));
        Assert.Null(await SaveAsync(admin, _ => { }, new(SecretStore.Masked, "synthetic-replacement-secret-0123456789", SecretStore.Masked, SecretStore.Masked)));

        var saved = await ReadSettingsAsync();
        Assert.Equal(("https://ntfy.sh", "hooks.example.test"), (saved.Ntfy.Server, saved.Webhook.Host));
        Assert.Equal([admin.Id!.Value, recipient.Id], saved.Email.UserIds.ToArray());
        Assert.False(saved.Email.Enabled);
        Assert.Equal(WebhookUrl, await GetSecretAsync(SecurityAlertSettings.WebhookUrlName));
        Assert.Equal(WebhookSecret, await GetSecretAsync(SecurityAlertSettings.WebhookSecretName));
        Assert.Equal("synthetic_topic_kept_0123", await GetSecretAsync(SecurityAlertSettings.NtfyTopicName));
        Assert.Null(await GetSecretAsync(SecurityAlertSettings.NtfyTokenName));
    }

    [Fact]
    public async Task The_page_says_when_alerts_go_nowhere_and_holds_tests_until_a_channel_is_on_and_saved()
    {
        await UseSettingsAsync();
        using var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("alerts-page-strip", GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/admin/security-alerts", UriKind.Relative), Ct);

        Assert.Contains("hp-alert-strip-warn", html, StringComparison.Ordinal);
        Assert.Contains("Not delivering: turn on email, a webhook or ntfy", html, StringComparison.Ordinal);
        Assert.Contains("Off. Turn it on to set the address and the signing secret.", html, StringComparison.Ordinal);
        Assert.Equal(3, html.Split("Turn it on and save first.").Length - 1);
        // The channels come before the events.
        Assert.True(html.IndexOf(">ntfy</h2>", StringComparison.Ordinal) < html.IndexOf(">What to alert on</h2>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_webhook_address_and_ntfy_topic_are_write_only_secrets_with_only_hosts_in_the_settings()
    {
        await UseSettingsAsync();
        var admin = await SignedInAdminAsync("alerts-secret-admin", GroupLevels.Admin);
        const string discord = "https://discord.example.test/api/webhooks/123/Synthetic0Webhook0Token";
        const string topic = "Synthetic-ntfy-topic-0123456789";

        Assert.Null(await SaveAsync(admin, s =>
        {
            s.Webhook = new() { Enabled = true };
            s.Ntfy = new() { Enabled = true, Server = "https://ntfy.example.test" };
        }, new(discord, WebhookSecret, topic, string.Empty)));

        var row = await ReadDbAsync(db => db.Settings.SingleAsync(s => s.Name == SecurityAlertSettings.Section, Ct));
        Assert.DoesNotContain("Synthetic0Webhook0Token", row.Json, StringComparison.Ordinal);
        Assert.DoesNotContain(topic, row.Json, StringComparison.Ordinal);
        Assert.Equal("discord.example.test", (await ReadSettingsAsync()).Webhook.Host);
        Assert.Equal(discord, await GetSecretAsync(SecurityAlertSettings.WebhookUrlName));
        Assert.Equal(topic, await GetSecretAsync(SecurityAlertSettings.NtfyTopicName));
        Assert.DoesNotContain(await EntriesAsync("alerts.settings"), e => e.Detail!.Contains("Synthetic0Webhook0Token", StringComparison.Ordinal) || e.Detail.Contains(topic, StringComparison.Ordinal));

        // Kept as they are; a topic doesn't follow the alerts to another ntfy server unless typed again.
        Assert.Null(await SaveAsync(admin, s =>
        {
            s.Webhook = new() { Enabled = true };
            s.Ntfy = new() { Enabled = true, Server = "https://ntfy.example.test" };
        }, Kept));
        Assert.Equal(discord, await GetSecretAsync(SecurityAlertSettings.WebhookUrlName));
        Assert.Equal(SecurityAlertsAdmin.ReenterNtfy, (await SaveAsync(admin, s => s.Ntfy = new() { Enabled = true, Server = "https://other.example.test" }, Kept))!.Message);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await SaveAsync(admin, s => s.Webhook = new() { Enabled = true }, new("http://plain.example.test/in", null, null, null)))!.Status);
    }

    [Fact]
    public async Task A_look_never_rewrites_the_settings_or_moves_anything_into_the_secret_store()
    {
        await UseWebhookAsync();
        // An address in the section itself (no released version wrote one) stays where it is: nothing moves it, so no
        // look or delivery writes the section an admin may be saving at that moment.
        await Factory.UpdateAsync(async db =>
        {
            var section = await db.Settings.SingleAsync(s => s.Name == SecurityAlertSettings.Section, Ct);
            section.Json = section.Json.Replace("\"host\":", "\"url\":\"https://plain.example.test/hook\",\"host\":", StringComparison.Ordinal);
            await db.SaveChangesAsync(Ct);
        });
        var before = await ReadDbAsync(db => db.Settings.AsNoTracking().SingleAsync(s => s.Name == SecurityAlertSettings.Section, Ct));

        await ScanAsync();
        await Factory.Services.GetRequiredService<SecurityAlertSender>()
            .DeliverAsync(new SecurityAlert(SecurityEvent.ImportRun, "No rewrite check", "Synthetic", Now, "no-rewrite-check"), Ct);

        var after = await ReadDbAsync(db => db.Settings.AsNoTracking().SingleAsync(s => s.Name == SecurityAlertSettings.Section, Ct));
        Assert.Equal((before.Json, before.Updated), (after.Json, after.Updated));
        Assert.Equal(WebhookUrl, await GetSecretAsync(SecurityAlertSettings.WebhookUrlName));
    }

    [Fact]
    public async Task An_address_lockout_is_reported_and_throttled_by_the_address_not_the_last_account_tried()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-last-tried", GroupLevels.User);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        // The same address locked twice; once as an older writer would have put it, on the last account tried.
        await AuditAsync(AuditAlerts.LockoutAction, $"ip=203.0.113.70 {AuditAlerts.LockedAddress}", null);
        await AuditAsync(AuditAlerts.LockoutAction, $"ip=203.0.113.70 {AuditAlerts.LockedAddress}", user);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal("Sign-in locked for 203.0.113.70", alert.Title);
        Assert.Equal("lockout:203.0.113.70", alert.ThrottleKey);
        Assert.Null(alert.Account);
        Assert.DoesNotContain(user.Username, alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admins_alone_failing_in_one_look_are_not_merged_into_one_more_alert()
    {
        await UseSettingsAsync();
        var admins = new List<User>();
        for (var i = 0; i < AuditAlerts.AggregateFrom; i++)
        {
            admins.Add(await Factory.AddUserAsync($"alerts-all-admins-{i}", GroupLevels.Admin));
        }

        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();
        foreach (var admin in admins)
        {
            await AuditAsync(AuditAlerts.LockoutAction, $"ip=198.51.100.90 {AuditAlerts.LockedAccount}", admin);
        }

        var raised = await ScanAsync();

        Assert.Equal(AuditAlerts.AggregateFrom, raised.Count(a => a.Title.StartsWith("Sign-in locked for admin alerts-all-admins-", StringComparison.Ordinal)));
        Assert.DoesNotContain(raised, a => a.ThrottleKey == SecurityAlertThrottle.ManyFailuresKey);
    }

    [Fact]
    public async Task The_new_device_check_reads_the_sign_ins_own_session_and_what_came_before_it()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-exact-session", GroupLevels.Admin);
        // A minute before: an earlier device, even though it's close to the sign-in.
        await AddSessionAsync(admin, FirefoxOnWindows, "203.0.113.5", Now.AddMinutes(-1));
        await ScanAsync();

        // Two sessions at the same moment from one address; the entry names the second.
        await AddSessionAsync(admin, FirefoxOnWindows, "203.0.113.6", Now);
        var chrome = await AddSessionAsync(admin, ChromeOnMac, "203.0.113.6", Now);
        await AuditAsync("signin.ok", "method=local ip=203.0.113.6", admin, chrome);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal(SecurityEvent.NewDevice, alert.Event);
        Assert.Contains("Chrome on macOS · 203.0.113.0/24", alert.Text, StringComparison.Ordinal);
    }
    [Fact]
    public async Task A_flood_of_failing_addresses_is_one_alert_and_a_new_admin_in_the_same_look_is_still_delivered()
    {
        await UseWebhookAsync(s => s.FailedSignInCount = 2);
        await ScanAsync();
        // A window of its own: failure alerts other tests raised on the shared clock must not have used up this one's cap.
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        // 200 IPv4 addresses and 50 addresses of one IPv6 /64, each over the limit, and a new admin, in one batch.
        var admin = await Factory.AddUserAsync("alerts-flood-admin", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            var addresses = Enumerable.Range(1, 200).Select(i => $"198.18.{i / 250}.{i % 250}")
                .Concat(Enumerable.Range(1, 50).Select(i => $"2001:db8:77:1::{i:x}"));
            foreach (var ip in addresses)
            {
                for (var i = 0; i < 2; i++)
                {
                    db.AuditLog.Add(new AuditEntry { Time = Now, Action = "signin.failed", Detail = $"ip={ip}" });
                }
            }

            await db.SaveChangesAsync(Ct);
        });

        var raised = await ScanAsync();

        Assert.Equal(SecurityEvent.NewAdmin, raised[0].Event);
        var flood = Assert.Single(raised, a => a.Event == SecurityEvent.FailedSignIns);
        Assert.Equal("Failed sign-ins for 201 accounts or addresses", flood.Title);

        await NextRequestAsync(r => r.Text.Contains($"\"title\":\"{admin.Username} is now an Admin\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_full_queue_keeps_room_for_urgent_alerts_and_counts_the_rest_into_one_summary()
    {
        await UseWebhookAsync();
        // Its own sender: only its own flood is counted into its summaries.
        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        await sender.StartAsync(Ct);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.Hold = hold.Task;
        bool urgent;
        int refused;
        try
        {
            refused = Enumerable.Range(0, SecurityAlertSender.Capacity + 50)
                .Count(i => !sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, $"Flood check {i}", "Synthetic", Now, $"flood-check:{i}")));
            urgent = sender.TryQueue(new SecurityAlert(SecurityEvent.AppPublic, "Urgent flood check", "Synthetic", Now, "urgent-flood-check"));
        }
        finally
        {
            _fixture.Hold = null;
            hold.SetResult();
        }

        Assert.True(refused > 0);
        Assert.True(urgent);
        // Usually one summary; more when deliveries finishing meanwhile made room part way through. Either may come first.
        var urgentSent = false;
        var summarised = 0;
        while (!urgentSent || summarised < refused)
        {
            var request = await NextRequestAsync(r => r.Text.Contains("Urgent flood check", StringComparison.Ordinal) || r.Text.Contains("security alerts held back", StringComparison.Ordinal));
            using var json = JsonDocument.Parse(request.Body);
            if (request.Text.Contains("Urgent flood check", StringComparison.Ordinal))
            {
                urgentSent = true;
            }
            else
            {
                summarised += json.RootElement.GetProperty("count").GetInt32();
            }
        }

        await sender.StopAsync(Ct);
        sender.Dispose();
        Assert.Equal(refused, summarised);
    }

    [Fact]
    public async Task A_look_that_fails_part_way_still_sends_what_it_raised_and_never_repeats_it()
    {
        await UseWebhookAsync();
        var admin = await Factory.AddUserAsync("alerts-partial-admin", GroupLevels.Admin);
        await ScanAsync();

        await AuditAsync("user.2fa.off", null, admin);
        await AuditAsync("signin.ok", "ip=192.0.2.1", admin, "alerts-partial-session");
        // The second entry looks up whose sign-in it is, and fails there.
        var failed = 0;
        _fixture.Reads.Before = sql => sql.StartsWith("SELECT \"u\".\"Username\", \"u\".\"GroupId\"", StringComparison.Ordinal) && Interlocked.Increment(ref failed) > 0
            ? throw new InvalidOperationException("A made-up failure.")
            : Task.CompletedTask;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(ScanAsync);
            await NextRequestAsync(r => r.Text.Contains("Two-factor sign-in turned off for admin alerts-partial-admin", StringComparison.Ordinal));
        }
        finally
        {
            _fixture.Reads.Before = null;
        }

        Assert.Equal(1, failed);
        Assert.DoesNotContain(await ScanAsync(), a => a.Account == admin.Username && a.Title.Contains("Two-factor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Decoys_that_use_up_the_failure_cap_cannot_hide_an_admin_lockout()
    {
        await UseWebhookAsync(s => s.FailedSignInCount = 2);
        var decoys = new List<User>();
        for (var i = 0; i < 10; i++)
        {
            decoys.Add(await Factory.AddUserAsync($"alerts-decoy-{i}", GroupLevels.User));
        }

        var admin = await Factory.AddUserAsync("alerts-decoy-admin", GroupLevels.Admin);
        // A window of its own, so earlier tests' failures don't count towards the cap.
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        async Task FailAsync(User user, int ip)
        {
            await AuditAsync("signin.failed", $"ip=192.0.2.{ip}", user);
            await AuditAsync("signin.failed", $"ip=192.0.2.{ip}", user);
        }

        // One decoy per look: the first five go out on their own and use up the cap; the sixth is a prompt note naming it.
        var raised = new List<SecurityAlert>();
        for (var i = 0; i < SecurityAlertThrottle.FailureCap + 1; i++)
        {
            await FailAsync(decoys[i], i + 1);
            raised.AddRange(await ScanAsync());
        }

        Assert.Equal(SecurityAlertThrottle.FailureCap, raised.Count(a => a.Title.StartsWith("2 failed sign-ins for alerts-decoy-", StringComparison.Ordinal)));
        var note = Assert.Single(raised, a => a.ThrottleKey == SecurityAlertThrottle.ManyFailuresKey);
        Assert.Contains("alerts-decoy-5", note.Text, StringComparison.Ordinal);

        // More decoys and the admin's lockout in one look: the lockout still goes out at once, named and urgent.
        for (var i = 6; i < 10; i++)
        {
            await FailAsync(decoys[i], i + 1);
        }

        await AuditAsync(AuditAlerts.LockoutAction, "ip=198.51.100.66", admin);
        raised = [.. await ScanAsync()];

        var lockout = Assert.Single(raised);
        Assert.Equal("Sign-in locked for admin alerts-decoy-admin", lockout.Title);
        Assert.True(SecurityAlertSender.IsUrgent(lockout));
        await NextRequestAsync(r => r.Text.Contains("Sign-in locked for admin alerts-decoy-admin", StringComparison.Ordinal));

        // The decoys held back are named in the window's summary, the admin first.
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        var summary = Assert.Single(await ScanAsync(), a => a.ThrottleKey == SecurityAlertThrottle.ManyFailuresKey);
        Assert.Contains("They were about alerts-decoy-admin, alerts-decoy-6", summary.Text, StringComparison.Ordinal);
        Assert.Contains("alerts-decoy-9", summary.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_try_of_a_delivery_uses_the_settings_and_secrets_it_started_with()
    {
        await UseSettingsAsync(s => s.Ntfy = new() { Enabled = true, Server = "https://ntfy-a.example.test" });
        await SetSecretAsync(SecurityAlertSettings.NtfyTopicName, "topic-a-synthetic");
        await SetSecretAsync(SecurityAlertSettings.NtfyTokenName, "token-a-synthetic");
        var sender = Factory.Services.GetRequiredService<SecurityAlertSender>();
        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Snapshot check", "Synthetic", Now, "snapshot-check");
        var tries = 0;
        _fixture.Respond = request =>
        {
            // Only this alert's requests: alerts other tests left pending may be delivered meanwhile.
            if (!request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("Snapshot check", StringComparison.Ordinal) ||
                Interlocked.Increment(ref tries) > 1)
            {
                return HttpStatusCode.OK;
            }

            // An admin moves the alerts to server B with its own topic and token while the first try fails.
            Task.Run(async () =>
            {
                await UseSettingsAsync(s => s.Ntfy = new() { Enabled = true, Server = "https://ntfy-b.example.test" });
                await SetSecretAsync(SecurityAlertSettings.NtfyTopicName, "topic-b-synthetic");
                await SetSecretAsync(SecurityAlertSettings.NtfyTokenName, "token-b-synthetic");
            }).GetAwaiter().GetResult();
            return HttpStatusCode.ServiceUnavailable;
        };
        try
        {
            await sender.DeliverAsync(alert, Ct);
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
        }

        await NextRequestAsync(r => r.Text.Contains("Snapshot check", StringComparison.Ordinal));
        var retried = await NextRequestAsync(r => r.Text.Contains("Snapshot check", StringComparison.Ordinal));
        Assert.Equal("ntfy-a.example.test", retried.Uri.Host);
        Assert.Equal("Bearer token-a-synthetic", retried.Headers["Authorization"]);
        Assert.Contains("topic-a-synthetic", retried.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_scheme_and_host_ignore_case_when_deciding_the_ntfy_server_changed()
    {
        Assert.True(SecurityAlertNetwork.SameServer("https://NTFY.example.test/team", "https://ntfy.example.test/team/"));
        Assert.False(SecurityAlertNetwork.SameServer("https://ntfy.example.test/team", "https://ntfy.example.test/TEAM"));
        Assert.False(SecurityAlertNetwork.SameServer("https://ntfy.example.test/?t=a", "https://ntfy.example.test/?t=A"));
        Assert.False(SecurityAlertNetwork.SameServer("https://ntfy.example.test", "https://ntfy.example.test:8443"));
        // A trailing slash only counts on the path; the query is the server's to read, as it is.
        Assert.False(SecurityAlertNetwork.SameServer("https://ntfy.example.test/?tenant=a", "https://ntfy.example.test/?tenant=a/"));
        Assert.Equal("https://ntfy.example.test/team/?tenant=a", SecurityAlertNetwork.PublishUri("https://ntfy.example.test/team?tenant=a").AbsoluteUri);
        Assert.Equal("https://ntfy.example.test/?tenant=a", SecurityAlertNetwork.PublishUri("https://ntfy.example.test?tenant=a").AbsoluteUri);
        await UseSettingsAsync(s => s.Ntfy = new() { Server = "https://ntfy.example.test/team" });
        await SetSecretAsync(SecurityAlertSettings.NtfyTokenName, NtfyToken);
        await SetSecretAsync(SecurityAlertSettings.NtfyTopicName, "synthetic_topic_case_0123");
        await ClearSecretAsync(SecurityAlertSettings.WebhookUrlName);
        var admin = await SignedInAdminAsync("alerts-server-case", GroupLevels.Admin);
        Assert.Equal(SecurityAlertsAdmin.ReenterNtfy, (await SaveAsync(admin, s => s.Ntfy = new() { Enabled = true, Server = "https://ntfy.example.test/TEAM" }, Kept))!.Message);
        Assert.Null(await SaveAsync(admin, s => s.Ntfy = new() { Enabled = true, Server = "https://NTFY.example.test/team" }, Kept));
    }

    [Theory]
    [InlineData("sso.jellyfin", "https://jf.example.test", "http://jf.example.test", true)]
    [InlineData("sso.jellyfin", "https://jf.example.test", "jf.example.test", true)]
    [InlineData("sso.seerr", "https://seerr.example.test", "http://seerr.example.test:5055", true)]
    [InlineData("sso.jellyfin", "https://jf.example.test", "https://jf2.example.test", false)]
    [InlineData("sso.jellyfin", "http://jf.example.test", "https://jf.example.test", false)]
    public void Leaving_https_for_plain_http_counts_as_weaker_tls(string section, string before, string after, bool weaker) =>
        Assert.Equal(weaker, HomePort.Web.Settings.CredentialBindings.WeakensTls(
            section, new System.Text.Json.Nodes.JsonObject { ["url"] = before }, new System.Text.Json.Nodes.JsonObject { ["url"] = after }));

    [Fact]
    public async Task Email_goes_to_each_admin_separately_and_only_the_refused_address_is_retried_and_audited()
    {
        await using var smtp = new SelfService.FakeSmtpServer { RefuseRecipient = to => to == "refused-admin@example.test" };
        await StoreAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = HomePort.Web.Mail.MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        });
        var good = await Factory.AddUserAsync("alerts-mail-good", GroupLevels.Admin);
        var refused = await Factory.AddUserAsync("alerts-mail-refused", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == good.Id, Ct)).Email = "good-admin@example.test";
            (await db.Users.SingleAsync(u => u.Id == refused.Id, Ct)).Email = "refused-admin@example.test";
            await db.SaveChangesAsync(Ct);
        });
        await UseSettingsAsync(s => s.Email = new() { Enabled = true, UserIds = [good.Id, refused.Id] });

        // A title of its own: any other alert still on its way while these settings are on goes to the same admins.
        var alert = new SecurityAlert(SecurityEvent.ImportRun, $"Per recipient check {Guid.NewGuid():N}", "Synthetic", Now, "per-recipient-check");
        await DeliverWithOwnSenderAsync(alert);

        Assert.Single(smtp.Messages, m => m.To == "good-admin@example.test" && m.Subject == SecurityAlertPayload.EmailSubject(alert));
        var rows = await ReadDbAsync(db => db.SecurityAlertDeliveries.Where(d => d.AlertId == alert.Id).ToListAsync(Ct));
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, d => d.Target!.StartsWith($"email:{good.Id}:", StringComparison.Ordinal) && d.Delivered && d.Attempts == 1 && d.Detail == "Sent to g***@example.test");
        Assert.Contains(rows, d => d.Target!.StartsWith($"email:{refused.Id}:", StringComparison.Ordinal) && !d.Delivered && d.Attempts == 3 && d.Detail.StartsWith("r***@example.test", StringComparison.Ordinal));
        var failures = await EntriesAsync(SecurityAlertSender.FailedAction);
        Assert.Contains(failures, e => e.Detail!.StartsWith("Email, import alert: r***@example.test", StringComparison.Ordinal));
        Assert.DoesNotContain(failures, e => e.Detail!.Contains("g***@example.test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Alert_email_goes_to_admins_other_addresses_too_each_address_once()
    {
        await using var smtp = new SelfService.FakeSmtpServer();
        await StoreAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = HomePort.Web.Mail.MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        });
        var first = await Factory.AddUserAsync("alerts-other-one", GroupLevels.Admin);
        var second = await Factory.AddUserAsync("alerts-other-two", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            var one = await db.Users.SingleAsync(u => u.Id == first.Id, Ct);
            (one.Email, one.OtherEmails) = ("one-admin@example.test", "team-alerts@example.test\none-phone@example.test");
            var two = await db.Users.SingleAsync(u => u.Id == second.Id, Ct);
            (two.Email, two.OtherEmails) = (null, "team-alerts@example.test\ntwo-phone@example.test");
            await db.SaveChangesAsync(Ct);
        });
        await UseSettingsAsync(s => s.Email = new() { Enabled = true, UserIds = [first.Id, second.Id] });

        var alert = new SecurityAlert(SecurityEvent.ImportRun, $"Other addresses check {Guid.NewGuid():N}", "Synthetic", Now, "other-addresses-check");
        await DeliverWithOwnSenderAsync(alert);

        Assert.Equal(
            ["one-admin@example.test", "one-phone@example.test", "team-alerts@example.test", "two-phone@example.test"],
            smtp.Messages.Where(m => m.Subject == SecurityAlertPayload.EmailSubject(alert)).Select(m => m.To).Order(StringComparer.Ordinal));
        var rows = await ReadDbAsync(db => db.SecurityAlertDeliveries.Where(d => d.AlertId == alert.Id).ToListAsync(Ct));
        Assert.Equal(4, rows.Select(d => d.Target).Distinct().Count());
        Assert.All(rows, d => Assert.True(d.Delivered));

        // Every admin's first address keeps the urgent-first order, so one with no primary address isn't left to the copies.
        var recipients = await ReadDbAsync(db => SecurityAlertChannels.RecipientsAsync(db, [first.Id, second.Id], Ct));
        Assert.Equal(["one-admin@example.test", "team-alerts@example.test"], recipients.Where(r => r.First).Select(r => r.Address));

        // An alert taken up again after an upgrade: "email:<user id>" says that admin's first address already had it.
        var resumed = new SecurityAlert(SecurityEvent.ImportRun, $"Resumed check {Guid.NewGuid():N}", "Synthetic", Now, "resumed-check");
        await Factory.UpdateAsync(async db =>
        {
            db.SecurityAlertDeliveries.Add(new() { Time = Now, Event = "import", Title = resumed.Title, Channel = "email", Delivered = true, AlertId = resumed.Id, Target = $"email:{first.Id}" });
            await db.SaveChangesAsync(Ct);
        });
        await DeliverWithOwnSenderAsync(resumed);
        Assert.Equal(
            ["one-phone@example.test", "team-alerts@example.test", "two-phone@example.test"],
            smtp.Messages.Where(m => m.Subject == SecurityAlertPayload.EmailSubject(resumed)).Select(m => m.To).Order(StringComparer.Ordinal));
        // What each try checks first: the address is still theirs (whatever its case) and they're still an Admin to email.
        Task<bool> StillAsync(int userId, string address) => ReadDbAsync(db =>
            SecurityAlertChannels.IsStillRecipientAsync(db, new EmailRecipient(userId, address, false), Ct));
        Assert.True(await StillAsync(first.Id, "ONE-Phone@example.test"));
        Assert.False(await StillAsync(first.Id, "two-phone@example.test"));
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == first.Id, Ct)).OtherEmails = "team-alerts@example.test";
            (await db.Users.SingleAsync(u => u.Id == second.Id, Ct)).Locked = true;
            await db.SaveChangesAsync(Ct);
        });
        Assert.False(await StillAsync(first.Id, "one-phone@example.test"));
        Assert.True(await StillAsync(first.Id, "one-admin@example.test"));
        Assert.False(await StillAsync(second.Id, "two-phone@example.test"));
    }

    [Fact]
    public async Task Urgent_alerts_go_before_the_backlog()
    {
        var sent = await SentInOrderAsync(new ManualTimers { StoppedAt = Now }, async sender =>
        {
            for (var i = 0; i < 6; i++)
            {
                Queue(sender, SecurityEvent.NewDevice, $"Order: ordinary {i}");
            }

            // Nothing is picked before a worker is free, or it would go before what is urgent by then. A sender that picks
            // early does so within this moment; on one that doesn't, waiting changes nothing.
            await WaitUntilAsync(() => Task.FromResult(sender.Waiting <= 6));
            await Task.Delay(200, Ct);
            Assert.Equal(6, sender.Waiting);
            Queue(sender, SecurityEvent.ProtectionOff, "Order: urgent");
        }, count: 7);

        Assert.Equal(["urgent", .. Enumerable.Range(0, 6).Select(i => $"ordinary {i}")], sent);
    }

    [Fact]
    public async Task Due_retries_wait_behind_a_new_urgent_alert_and_urgent_ones_before_everything_ordinary()
    {
        var clock = new ManualTimers { StoppedAt = Now };
        _fixture.Respond = request => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("Order: retried", StringComparison.Ordinal)
            ? HttpStatusCode.ServiceUnavailable
            : HttpStatusCode.OK;
        try
        {
            var sent = await SentInOrderAsync(clock, async sender =>
            {
                // All of them due at once, as after a receiver that was away for a while.
                clock.FireAll();
                await WaitUntilAsync(() => Task.FromResult(sender.Waiting == 6));
                _fixture.Respond = _ => HttpStatusCode.OK;
                Queue(sender, SecurityEvent.NewDevice, "Order: ordinary");
                Queue(sender, SecurityEvent.ProtectionOff, "Order: urgent");
            }, count: 8, before: async sender =>
            {
                for (var i = 0; i < 5; i++)
                {
                    Queue(sender, SecurityEvent.NewDevice, $"Order: retried {i}");
                }

                Queue(sender, SecurityEvent.ProtectionOff, "Order: retried urgent");
                await clock.WaitForTimersAsync(6, Ct);
            });

            Assert.Equal(["urgent", "retried urgent"], sent.Take(2));
            Assert.Equal(["retried 0", "retried 1", "retried 2", "retried 3", "retried 4"], sent.Skip(2).Take(5).Order(StringComparer.Ordinal));
            Assert.Equal("ordinary", sent[7]);
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
        }
    }

    [Fact]
    public async Task An_ordinary_alert_is_not_passed_over_for_ever()
    {
        var sent = await SentInOrderAsync(new ManualTimers { StoppedAt = Now }, sender =>
        {
            Queue(sender, SecurityEvent.NewDevice, "Order: ordinary");
            for (var i = 0; i < SecurityAlertSender.PassOver + 3; i++)
            {
                Queue(sender, SecurityEvent.ProtectionOff, $"Order: urgent {i}");
            }

            return Task.CompletedTask;
        }, count: SecurityAlertSender.PassOver + 4);

        Assert.Equal(SecurityAlertSender.PassOver, sent.IndexOf("ordinary"));
        Assert.Equal(Enumerable.Range(0, SecurityAlertSender.PassOver + 3).Select(i => $"urgent {i}"), sent.Where(title => title != "ordinary"));
    }

    [Fact]
    public async Task A_mail_server_that_hangs_holds_up_no_webhook()
    {
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var smtp = new SelfService.FakeSmtpServer { Hang = hang.Task };
        await UseWebhookAndMailAsync(smtp, "alerts-hung-mail");
        var clock = new ManualTimers { StoppedAt = Now };
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services, clock, new SecurityAlertRetry([TimeSpan.FromMinutes(1)]));
        await sender.StartAsync(Ct);
        try
        {
            for (var i = 0; i < SecurityAlertSender.Parallel; i++)
            {
                Queue(sender, SecurityEvent.NewDevice, $"Hung mail {i}");
            }

            await WaitUntilAsync(() => Task.FromResult(smtp.Hung == SecurityAlertSender.Parallel));
            Queue(sender, SecurityEvent.ProtectionOff, "Hung mail: urgent");
            await NextRequestAsync(r => r.Text.Contains("Hung mail: urgent", StringComparison.Ordinal));

            // An email that had given up would wait for its retry by now: all of them still hang.
            Assert.Equal(0, clock.Count);
            Assert.Empty(smtp.Messages);
        }
        finally
        {
            hang.TrySetResult();
            await sender.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task A_webhook_that_hangs_holds_up_no_mail()
    {
        await using var smtp = new SelfService.FakeSmtpServer();
        await UseWebhookAndMailAsync(smtp, "alerts-hung-webhook");
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualTimers { StoppedAt = Now };
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services, clock, new SecurityAlertRetry([TimeSpan.FromMinutes(1)]));
        await sender.StartAsync(Ct);
        try
        {
            _fixture.Held.Clear();
            _fixture.Hold = hang.Task;
            for (var i = 0; i < SecurityAlertSender.Parallel; i++)
            {
                Queue(sender, SecurityEvent.NewDevice, $"Hung webhook {i}");
            }

            await WaitUntilAsync(() => Task.FromResult(_fixture.Held.Count(body => body.Contains("Hung webhook", StringComparison.Ordinal)) == SecurityAlertSender.Parallel));
            Queue(sender, SecurityEvent.ProtectionOff, "Hung webhook: urgent");
            await smtp.WaitForAsync(m => m.Subject.Contains("Hung webhook: urgent", StringComparison.Ordinal));

            Assert.Equal(0, clock.Count);
        }
        finally
        {
            _fixture.Hold = null;
            hang.TrySetResult();
            await sender.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task After_a_restart_each_channel_still_sends_an_alert_once()
    {
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var smtp = new SelfService.FakeSmtpServer { Hang = hang.Task };
        await UseWebhookAndMailAsync(smtp, "alerts-line-restart");
        var alert = new SecurityAlert(SecurityEvent.NewDevice, $"Restart between channels {Guid.NewGuid():N}", "Synthetic", Now, "restart-between-channels");
        Task<List<SecurityAlertDelivery>> RowsAsync() => ReadDbAsync(db => db.SecurityAlertDeliveries.AsNoTracking().Where(d => d.AlertId == alert.Id).ToListAsync(Ct));

        List<SecurityAlert> pending;
        using (var first = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services))
        {
            await first.StartAsync(Ct);
            Assert.True(first.TryQueue(alert));
            // The webhook is done and the email isn't when HomePort stops.
            await WaitUntilAsync(async () => smtp.Hung == 1 && (await RowsAsync()).Count == 1);
            pending = first.Pending();
            await first.StopAsync(Ct);
        }

        Assert.Equal(alert.Id, Assert.Single(pending).Id);
        await NextRequestAsync(r => r.Text.Contains(alert.Title, StringComparison.Ordinal));
        smtp.Hang = null;

        using var second = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        second.Restore(pending, new Dictionary<SecurityEvent, int>());
        await second.StartAsync(Ct);
        await second.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        await second.StopAsync(Ct);

        Assert.Single(smtp.Messages, m => m.Subject == SecurityAlertPayload.EmailSubject(alert));
        while (_fixture.Requests.Reader.TryRead(out var request))
        {
            Assert.DoesNotContain(alert.Title, request.Text, StringComparison.Ordinal);
        }

        var rows = await RowsAsync();
        Assert.Equal(["email", "webhook"], rows.Select(d => d.Channel).Order(StringComparer.Ordinal));
        Assert.All(rows, d => Assert.True(d.Delivered));
    }

    // Both channels on, with email to one new admin.
    private async Task UseWebhookAndMailAsync(SelfService.FakeSmtpServer smtp, string admin)
    {
        await StoreAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = HomePort.Web.Mail.MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        });
        var user = await Factory.AddUserAsync(admin, GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).Email = $"{admin}@example.test";
            await db.SaveChangesAsync(Ct);
        });
        await UseWebhookAsync(s => s.Email = new() { Enabled = true, UserIds = [user.Id] });
    }

    private void Queue(SecurityAlertSender sender, SecurityEvent kind, string title) =>
        Assert.True(sender.TryQueue(new SecurityAlert(kind, title, "Synthetic", Now, title)));

    // The order a sender of its own sends "Order: ..." alerts in. Every worker is held by the receiver while queue adds
    // them, then one is let go, so it alone takes everything that waits, one after the other. (With all of them free the
    // order of arrival says little: three can get through a backlog while the fourth still prepares the urgent alert.)
    private async Task<List<string>> SentInOrderAsync(ManualTimers clock, Func<SecurityAlertSender, Task> queue, int count, Func<SecurityAlertSender, Task>? before = null)
    {
        await UseWebhookAsync();
        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services, clock, new SecurityAlertRetry([TimeSpan.FromMinutes(1)]));
        await sender.StartAsync(Ct);
        var one = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var others = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task HeldAsync(int workers) => WaitUntilAsync(() => Task.FromResult(_fixture.Held.Count(body => body.Contains("Holds a worker", StringComparison.Ordinal)) == workers));
        try
        {
            if (before is not null)
            {
                await before(sender);
            }

            _fixture.Held.Clear();
            _fixture.Hold = one.Task;
            Queue(sender, SecurityEvent.NewDevice, "Holds a worker 0");
            await HeldAsync(1);
            _fixture.Hold = others.Task;
            for (var i = 1; i < SecurityAlertSender.Parallel; i++)
            {
                Queue(sender, SecurityEvent.NewDevice, $"Holds a worker {i}");
            }

            await HeldAsync(SecurityAlertSender.Parallel);
            _fixture.Hold = null;
            await queue(sender);
            while (_fixture.Requests.Reader.TryRead(out _))
            {
                // Earlier requests, such as the first tries of what is retried.
            }

            one.SetResult();
            var sent = new List<string>();
            while (sent.Count < count)
            {
                var request = await NextRequestAsync(r => r.Text.Contains("\"title\":\"Order: ", StringComparison.Ordinal));
                using var json = JsonDocument.Parse(request.Body);
                sent.Add(json.RootElement.GetProperty("title").GetString()!["Order: ".Length..]);
            }

            return sent;
        }
        finally
        {
            _fixture.Hold = null;
            one.TrySetResult();
            others.TrySetResult();
            await sender.StopAsync(Ct);
            sender.Dispose();
        }
    }

    [Fact]
    public async Task A_delivery_waiting_to_retry_holds_no_worker()
    {
        await UseWebhookAsync();
        // Its own sender, whose backoff never ends in this test (the clock's timers only fire when told).
        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services, new SecurityAlertRetry([TimeSpan.FromHours(1)]));
        await sender.StartAsync(Ct);
        _fixture.Respond = request => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("Backoff check", StringComparison.Ordinal)
            ? HttpStatusCode.ServiceUnavailable
            : HttpStatusCode.OK;
        try
        {
            for (var i = 0; i < 8; i++)
            {
                sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, $"Backoff check {i}", "Synthetic", Now, $"backoff-check:{i}"));
            }

            sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, "After the backoff", "Synthetic", Now, "after-backoff"));
            await NextRequestAsync(r => r.Text.Contains("After the backoff", StringComparison.Ordinal));
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
            await sender.StopAsync(Ct);
            sender.Dispose();
        }
    }

    [Fact]
    public async Task Failures_counted_while_catching_up_on_a_backlog_are_not_dropped_by_the_wall_clock()
    {
        await UseSettingsAsync(s => s.FailedSignInCount = 2);
        var user = await Factory.AddUserAsync("alerts-catch-up", GroupLevels.User);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        // Two failures 20 minutes ago (older than the window by the wall clock), a full batch of other entries apart.
        var then = Now.AddMinutes(-20);
        await Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = then, UserId = user.Id, Username = user.Username, Action = "signin.failed", Detail = "ip=203.0.113.44" });
            for (var i = 0; i < SecurityAlertWatcher.BatchSize; i++)
            {
                db.AuditLog.Add(new AuditEntry { Time = then, Action = "tab.update", Detail = "Tab 1 'Filler'" });
            }

            db.AuditLog.Add(new AuditEntry { Time = then.AddSeconds(1), UserId = user.Id, Username = user.Username, Action = "signin.failed", Detail = "ip=203.0.113.44" });
            await db.SaveChangesAsync(Ct);
        });

        Assert.DoesNotContain(await ScanAsync(), a => a.Account == user.Username);
        var alert = Assert.Single(await ScanAsync(), a => a.Account == user.Username);
        Assert.Equal("2 failed sign-ins for alerts-catch-up", alert.Title);
    }

    [Fact]
    public async Task A_summary_is_not_sent_for_an_event_switched_off_since()
    {
        await UseSettingsAsync();
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        await AuditAsync("import.organizr", "1 users", null);
        await AuditAsync("import.organizr", "1 users", null);
        Assert.Single(await ScanAsync(), a => a.ThrottleKey == "import");

        await UseSettingsAsync(s => s.ImportRun = false);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));

        Assert.DoesNotContain(await ScanAsync(), a => a.ThrottleKey == "import");
    }

    [Fact]
    public async Task Undelivered_alerts_and_the_last_seen_tls_options_survive_a_restart()
    {
        await UseWebhookAsync();
        await StoreAsync(LdapSettings.Section, new LdapSettings { Hosts = ["ldaps://dc-restart.example.test"], VerifyCertificate = true });
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.Hold = hold.Task;
        try
        {
            // An import alert is still on its way when HomePort stops; then a weaker directory setting is saved offline.
            await AuditAsync("import.organizr", "2 users", null);
            var pending = Assert.Single(await ScanAsync(), a => a.ThrottleKey == "import");
            await Watcher.StopAsync(Ct);
            await StoreAsync(LdapSettings.Section, new LdapSettings { Hosts = ["ldaps://dc-restart.example.test"], VerifyCertificate = false });

            var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
            using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle(), sender);
            var raised = await restarted.ScanAsync(Ct);

            Assert.Contains(sender.Pending(), a => a.Id == pending.Id);
            Assert.Contains(raised, a => a.Title == "Directory (LDAP): TLS check weakened");
            sender.Dispose();
        }
        finally
        {
            _fixture.Hold = null;
            hold.SetResult();
        }
    }

    [Fact]
    public async Task A_new_admin_s_alert_names_what_changed_about_the_account_before_and_is_not_held_back()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-was-admin", GroupLevels.Admin);
        var old = await Factory.AddUserAsync("alerts-long-ago", GroupLevels.User);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        await AuditAsync("user.update", $"User {old.Id} '{old.Username}': email", null);
        _fixture.Clock.Advance(TimeSpan.FromDays(31));
        await ScanAsync();

        await SetGroupAsync(user, GroupLevels.User, "alerts-actor");
        await ChangeEmailsAsync([user.Id], new(7, "alerts-actor"), "elsewhere");
        Assert.Contains(await ScanAsync(), a => a.Title == "New email address for admin alerts-was-admin" && a.Always);
        await AuditAsync("user.update", $"User {user.Id} '{user.Username}': email", null);
        await AuditAsync("oidc.link", "Linked keycloak", user);
        await AuditAsync("user.delete", $"User 99999 '{user.Username.ToUpperInvariant()}'", null);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        await SetGroupAsync(old, GroupLevels.Admin, "alerts-actor");

        var raised = await ScanAsync();
        var alert = Assert.Single(raised, a => a.Title == "alerts-was-admin is now an Admin");
        Assert.True(alert.Always);
        Assert.Contains("Its email address was changed on ", alert.Text, StringComparison.Ordinal);
        Assert.Contains("A sign-in was linked to it on ", alert.Text, StringComparison.Ordinal);
        Assert.Contains("Another account with this user name was deleted on ", alert.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("@", alert.Text, StringComparison.Ordinal);
        var plain = Assert.Single(raised, a => a.Title == "alerts-long-ago is now an Admin");
        Assert.False(plain.Always);
        Assert.DoesNotContain("email", plain.Text, StringComparison.Ordinal);

        // Again with nothing new to say waits for the summary, and something new doesn't.
        for (var i = 0; i < 5; i++)
        {
            await SetGroupAsync(user, GroupLevels.User, "alerts-actor");
            await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        }

        Assert.DoesNotContain(await ScanAsync(), a => a.Title == alert.Title);
        await SetGroupAsync(user, GroupLevels.User, "alerts-actor");
        await AuditAsync("oidc.link", "Linked entra", user);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        Assert.Single(await ScanAsync(), a => a.Title == alert.Title);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        var summary = Assert.Single(await ScanAsync(), a => a.Title == "5 more: " + alert.Title);
        Assert.True(summary.Always);
    }

    [Theory]
    [InlineData("user.update", "User {0} 'x': username, email, group 3 to 4", true)]
    [InlineData("user.attributes", "User {0} 'x': email, other emails from Keycloak", true)]
    [InlineData("user.attributes", "User {0} 'x': username, email from SHIP; was 'y'", true)]
    // From before the old name had quotes of its own: whatever it can mean is named.
    [InlineData("user.attributes", "User {0} 'x': username, email from SHIP; was 'y; was 'z'", true)]
    [InlineData("user.attributes", "User {0} 'x': username, email from SHIP; was 'o'brien'", true)]
    [InlineData("user.attributes", "User {0} 'x': username, email from SHIP; was 'y': username from SHIP; was 'z'", true)]
    [InlineData("user.attributes", "User {0} 'y': email from SHIP; was 'z': username from SHIP; was 'x'", true)]
    [InlineData("user.attributes", "User {0} 'x': email from Sam's sign-in", true)]
    [InlineData("user.attributes", "User {0} 'x': username from SHIP; was 'a, email, b'", false)]
    [InlineData("user.attributes", "User {0} 'y': email from SHIP': display name from SHIP", false)]
    [InlineData("user.attributes", "User {0} 'x': email, as before SHIP", true)]
    [InlineData("user.attributes", "User {0} 'x': email (same address) from SHIP", false)]
    [InlineData("user.update", "User {0} 'bob': email; was 'alice'", false)]
    [InlineData("user.update", "User {0} 'bob': email; was 'alice': email", true)]
    [InlineData("user.attributes", "User {0} 'x; was 'y': email from SHIP; was 'z'", true)]
    [InlineData("user.admin-email", "User {0} 'x': email removed", true)]
    [InlineData("user.update", "User {0} 'x': email (same address)", false)]
    [InlineData("user.attributes", "User {0} 'x': other emails from Keycloak", false)]
    [InlineData("user.attributes", "User {0} 'john': email, smith': display name from SHIP", false)]
    [InlineData("user.attributes", "User {0} 'x': username from SHIP; was 'john\u2019: email, smith'", false)]
    public async Task A_new_admin_s_alert_names_only_another_email_address(string action, string detail, bool named)
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-named-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await ScanAsync();
        await AuditAsync(action, string.Format(System.Globalization.CultureInfo.InvariantCulture, detail, user.Id), null);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");

        var alert = Assert.Single(await ScanAsync(), a => a.Title == $"{user.Username} is now an Admin");
        Assert.Equal(named, alert.Text.Contains("Its email address was changed", StringComparison.Ordinal));
    }

    /// <summary>An entry that has the name apart is read one way, whatever the name or the source's label holds.</summary>
    [Theory]
    [InlineData("x", "email, other emails from Keycloak", true)]
    [InlineData("x", "username, email removed from Sam's sign-in", true)]
    [InlineData("x", "username, email from SHIP; was 'y': username from SHIP; was 'z'", true)]
    [InlineData("john': email from evil", "email from SHIP; was 'x'", true)]
    [InlineData("john': email from evil", "display name from Keycloak", false)]
    [InlineData("john': email from evil", "username from SHIP; was 'x'", false)]
    [InlineData("x", "username from SHIP; was 'y': email from SHIP; was 'z'", false)]
    [InlineData("x", "username from SHIP; was 'a, email, b'", false)]
    [InlineData("x", "display name from One, email from Two", false)]
    [InlineData("x", "email (same address) from SHIP", false)]
    [InlineData("x", "email, as before SHIP", true)]
    public async Task A_name_or_label_is_never_taken_for_a_change(string name, string changed, bool named)
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-apart-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await ScanAsync();
        await AuditAsync("user.attributes", $"User {user.Id} '{name}': {changed}", new User { Id = user.Id, Username = name });
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");

        var alert = Assert.Single(await ScanAsync(), a => a.Title == $"{user.Username} is now an Admin");
        Assert.Equal(named, alert.Text.Contains("Its email address was changed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_deleted_account_with_a_name_that_only_reads_like_this_one_isn_t_named()
    {
        await UseSettingsAsync();
        var gone = Random.Shared.Next(1_000_000, int.MaxValue);
        var user = await Factory.AddUserAsync("alerts-reads-like", GroupLevels.User);
        await ScanAsync();
        await AuditAsync("user.attributes", $"User {gone} 'alerts-reads-like': x': display name from Keycloak", new User { Id = gone, Username = "alerts-reads-like': x" });
        await AuditAsync("user.delete", $"User {gone} 'alerts-renamed'", null);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        Assert.DoesNotContain("was deleted", Assert.Single(await ScanAsync(), a => a.Title == "alerts-reads-like is now an Admin").Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The account is found to be an Admin before its entries are read, and then they come. What the first alert named isn't
    /// told again, and what it didn't name is told by itself.
    /// </summary>
    [Theory]
    [InlineData("user.password-reset", "User {0} '{1}'", "Its password was reset on ", false)]
    [InlineData("user.password-reset", "User {0} '{1}'", "Its password was reset on ", true)]
    [InlineData("user.2fa.reset", "two-factor sign-in turned off for user {0}", "Its two-factor sign-in was reset on ", false)]
    [InlineData("user.2fa.reset", "two-factor sign-in turned off for user {0}", "Its two-factor sign-in was reset on ", true)]
    [InlineData("user.2fa.off", "User {0} '{1}' through the API", "They turned off their two-factor sign-in themselves on ", true)]
    [InlineData("user.attributes", "User {0} '{1}': email from Keycloak", "Its email address was changed on ", false)]
    [InlineData("user.attributes", "User {0} '{1}': email from Keycloak", "Its email address was changed on ", true)]
    [InlineData("user.sso-link", "User {0} '{1}' linked to keycloak", "A sign-in was linked to it on ", false)]
    [InlineData("user.sso-link", "User {0} '{1}' linked to keycloak", "A sign-in was linked to it on ", true)]
    [InlineData("user.delete", "User 99998 '{1}'", "Another account with this user name was deleted on ", false)]
    [InlineData("user.delete", "User 99998 '{1}'", "Another account with this user name was deleted on ", true)]
    public async Task What_waits_in_the_next_batch_is_told_once_with_the_new_admin(string action, string detail, string says, bool restart)
    {
        await UseWebhookAsync();
        var user = await AddAheadOfItsEntriesAsync();
        await AuditAsync(action, string.Format(System.Globalization.CultureInfo.InvariantCulture, detail, user.Id, user.Username), action == "user.2fa.off" ? user : null);
        await AuditAsync("user.update", $"User {user.Id} '{user.Username}': password, group 1 to 0, from Organizr", null);

        var first = Assert.Single(await ScanAsync(), a => a.Account == user.Username);
        Assert.Equal($"{user.Username} is now an Admin", first.Title);
        Assert.Contains(says.StartsWith("Its password", StringComparison.Ordinal) ? "Its password was set again by an import on " : says, first.Text, StringComparison.Ordinal);
        Assert.Contains("Its password was set again by an import on ", first.Text, StringComparison.Ordinal);

        // Killed: only what the look saved survives.
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle(), sender);
        var next = await (restart ? restarted : Watcher).ScanAsync(Ct);
        // The alert named the import's reset, the last one, so the one before it is still to be told.
        Assert.Equal(action == "user.password-reset" ? [$"Password reset for admin {user.Username}"] : [], next.Where(a => a.Account == user.Username).Select(a => a.Title));

        // A later one is news.
        await AuditAsync("user.update", $"User {user.Id} '{user.Username}': password, from Organizr", null);
        Assert.Single(await (restart ? restarted : Watcher).ScanAsync(Ct), a => a.Title == $"Password set again for admin {user.Username}");
        if (restart)
        {
            // The watcher the other tests share reads on from where it was.
            await ScanAsync();
        }
    }

    /// <summary>With no channel nobody is told, so a reset the next look comes to alerts once there is one. What was read long before doesn't.</summary>
    [Fact]
    public async Task A_reset_named_while_no_channel_was_on_is_told_by_itself_and_older_ones_are_not()
    {
        await UseSettingsAsync();
        var old = await Factory.AddUserAsync("alerts-no-channel", GroupLevels.Admin);
        await ScanAsync();
        for (var day = 0; day < 5; day++)
        {
            await AuditAsync("user.password-reset", $"User {old.Id} 'alerts-no-channel'", null);
            await ScanAsync();
            _fixture.Clock.Advance(TimeSpan.FromDays(1));
        }

        var user = await AddAheadOfItsEntriesAsync();
        await AuditAsync("user.update", $"User {user.Id} '{user.Username}': password, group 1 to 0, from Organizr", null);
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        using var watcher = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle(), sender);
        Assert.Single(await watcher.ScanAsync(Ct), a => a.Title == $"{user.Username} is now an Admin");
        Assert.Empty(SecurityAlertState.Load(Path.Combine(Factory.DataPath, SecurityAlertState.FileName))!.ToldResets);

        await UseWebhookAsync();
        var raised = await watcher.ScanAsync(Ct);
        Assert.Single(raised, a => a.Title == $"Password set again for admin {user.Username}");
        Assert.DoesNotContain(raised, a => a.Account == old.Username);
        await ScanAsync();
        await ScanAsync();
    }

    [Fact]
    public async Task A_reset_is_told_by_itself_when_the_alert_that_named_it_had_no_place()
    {
        await UseWebhookAsync();
        var user = await AddAheadOfItsEntriesAsync();
        await AuditAsync("user.update", $"User {user.Id} '{user.Username}': password, group 1 to 0, from Organizr", null);

        // Never started, so nothing leaves it.
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        for (var i = 0; sender.TryQueue(new SecurityAlert(SecurityEvent.NewAdmin, "Filler", "Filler", Now, "filler") { Always = true }); i++)
        {
            Assert.True(i < 10_000);
        }

        using var watcher = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle(), sender);
        Assert.Single(await watcher.ScanAsync(Ct), a => a.Title == $"{user.Username} is now an Admin");
        Assert.Single(await watcher.ScanAsync(Ct), a => a.Title == $"Password set again for admin {user.Username}");
        await ScanAsync();
        await ScanAsync();
    }

    [Fact]
    public async Task A_reset_is_told_by_itself_when_the_alert_that_named_it_was_held_back_after_a_restart()
    {
        await UseSettingsAsync();
        var user = await AddAheadOfItsEntriesAsync();
        await AuditAsync("user.update", $"User {user.Id} '{user.Username}': password, group 1 to 0, from Organizr", null);

        // The same alert went out just before the restart.
        var before = new SecurityAlertThrottle();
        await using var scope = Factory.Services.CreateAsyncScope();
        var (alert, resets) = await AuditAlerts.NewAdminAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), user.Id, user.Username, GroupLevels.Admin, null, Now, null, Ct);
        Assert.Single(resets);
        Assert.True(before.TryPass(alert, Now, out _));
        var throttle = new SecurityAlertThrottle();
        throttle.Restore(System.Text.Json.JsonSerializer.Deserialize<ThrottleState>(System.Text.Json.JsonSerializer.Serialize(before.Checkpoint())));

        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        using var watcher = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, throttle, sender);
        Assert.DoesNotContain(await watcher.ScanAsync(Ct), a => a.Account == user.Username);
        Assert.Single(await watcher.ScanAsync(Ct), a => a.Title == $"Password set again for admin {user.Username}");
        await ScanAsync();
        await ScanAsync();
    }

    [Fact]
    public async Task The_summary_of_resets_says_which_way_they_came()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-which-way", GroupLevels.Admin);
        var actor = await Factory.AddUserAsync("alerts-way-actor", GroupLevels.Admin);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        for (var i = 0; i < 3; i++)
        {
            await Factory.UpdateAsync(async db =>
            {
                db.AuditLog.Add(new AuditEntry { Time = Now, UserId = actor.Id, Username = actor.Username, Action = "user.password-reset", Detail = $"User {admin.Id} '{admin.Username}'", Via = "api:12" });
                await db.SaveChangesAsync(Ct);
            });
        }

        Assert.Single(await ScanAsync(), a => a.Account == admin.Username);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        Assert.Contains("like \"Password reset for admin alerts-which-way\", by a script (API token 12 of alerts-way-actor), were held back",
            Assert.Single(await ScanAsync(), a => a.Title.StartsWith("2 more: Password reset", StringComparison.Ordinal)).Text, StringComparison.Ordinal);
    }

    // A Co-Admin who is an Admin in the database, with a whole batch of entries before the ones that say so.
    private async Task<User> AddAheadOfItsEntriesAsync()
    {
        var user = await Factory.AddUserAsync($"alerts-ahead-{Random.Shared.Next(1_000_000)}", GroupLevels.CoAdmin);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).GroupId = GroupLevels.Admin;
            for (var i = 0; i < SecurityAlertWatcher.BatchSize; i++)
            {
                db.AuditLog.Add(new AuditEntry { Time = Now, Action = "tab.update", Detail = "Tab 1 'Filler'" });
            }

            await db.SaveChangesAsync(Ct);
        });
        return user;
    }

    [Theory]
    [InlineData("user.password-reset", "User {0} 'x'", PasswordReset)]
    [InlineData("user.password-reset", "User {0} 'x'", PasswordReset, true)]
    [InlineData("user.password_reset", "User {0} 'x': password; reset with an emailed link; 1 session(s) signed out; ip=192.0.2.1", PasswordReset, true)]
    [InlineData("user.update", "User {0} 'x': group 3 to 4, password", PasswordReset)]
    [InlineData("user.update", "User {0} 'bob': password; was 'alice': password", PasswordReset)]
    [InlineData("user.2fa.reset", "two-factor sign-in turned off for user {0}", SecondStepReset)]
    [InlineData("user.2fa.off", null, SecondStepOff, true)]
    [InlineData("user.2fa.off", "User {0} 'x' through the API", SecondStepOff, true)]
    [InlineData("user.2fa.off", null, null)]
    [InlineData("user.update", "User {0} 'x': password", null, true)]
    [InlineData("user.update", "User {0} 'bob': password; was 'alice'", null)]
    [InlineData("user.update", "User {0} 'bob': password; was 'alice': locked", null)]
    [InlineData("user.password_change", "User {0} 'x': password; 1 other session(s) signed out", null, true)]
    [InlineData("user.password_reset.rejected", "User {0} 'x': password", null)]
    [InlineData("user.update", "User {0} 'password': locked", null)]
    [InlineData("user.update", "User {0} 'x': password', 'y': locked", null)]
    [InlineData("user.password-reset", "User {0}9 'x'", null)]
    [InlineData("user.2fa.reset", "two-factor sign-in turned off for user {0}9", null)]
    public async Task A_new_admin_s_alert_names_a_recent_reset(string action, string? detail, string? named, bool themselves = false)
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-reset-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await ScanAsync();
        var by = themselves ? user : await Factory.AddUserAsync("alerts-by-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        detail = detail is null ? null : string.Format(System.Globalization.CultureInfo.InvariantCulture, detail, user.Id);
        await AuditAsync(action, detail, by);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");

        var alert = Assert.Single(await ScanAsync(), a => a.Title == $"{user.Username} is now an Admin");
        Assert.Equal(named is not null, alert.Always);
        foreach (var words in new[] { PasswordReset, SecondStepReset, SecondStepOff })
        {
            Assert.Equal(words == named, alert.Text.Contains($" {words} on ", StringComparison.Ordinal));
        }

        if (named is null)
        {
            return;
        }

        // The same reset again waits for the summary, and another one doesn't.
        await SetGroupAsync(user, GroupLevels.User, "alerts-actor");
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        Assert.DoesNotContain(await ScanAsync(), a => a.Title == alert.Title);
        await SetGroupAsync(user, GroupLevels.User, "alerts-actor");
        await AuditAsync(action, detail, by);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        Assert.Single(await ScanAsync(), a => a.Title == alert.Title);
    }

    private const string PasswordReset = "Its password was reset";
    private const string SecondStepReset = "Its two-factor sign-in was reset";
    private const string SecondStepOff = "They turned off their two-factor sign-in themselves";

    [Theory]
    [InlineData("user.password-reset", "User {0} 'x'", null, false, "by the Admin alerts-resetter")]
    [InlineData("user.password-reset", "User {0} 'x'", "api:12", false, "by a script (API token 12 of alerts-resetter)")]
    [InlineData("user.password-reset", "User {0} 'x'", "api:12", true, "by a script (API token 12 of ")]
    [InlineData("user.password-reset", "User {0} 'x'", "api", false, "by the Admin alerts-resetter")]
    [InlineData("user.password-reset", "User {0} 'x'", "command line", null, "on the server's command line")]
    [InlineData("user.password_reset", "User {0} 'x': password; reset with an emailed link; 1 session(s) signed out; ip=192.0.2.1", null, true, "through an emailed link")]
    [InlineData("user.update", "User {0} 'x': username, password", null, false, "by the Admin alerts-resetter")]
    [InlineData("user.update", "User {0} 'x': password", "Organizr API", null, "by a script (HomePort's API key)")]
    [InlineData("user.update", "User {0} 'x': email, password, from Organizr", null, false, "by an import from Organizr")]
    [InlineData("user.update", "User {0} 'x': password, from Organizr", null, true, "by an import from Organizr")]
    [InlineData("user.update", "User {0} 'x': password, from Organizr", "command line", null, "by an import from Organizr")]
    [InlineData("user.update", "User {0} 'x': password", null, true, null)]
    [InlineData("user.update", "User {0} 'x': group 0 to 1, local password copy removed, from directory group mapping", null, null, null)]
    [InlineData("user.update", "User {0} 'x': password; was 'y'", null, false, null)]
    [InlineData("user.password_change", "User {0} 'x': password; 1 other session(s) signed out", null, true, null)]
    public async Task An_admin_s_password_reset_has_an_alert_of_its_own(string action, string detail, string? through, bool? themselves, string? how)
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-owner-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.CoAdmin);
        var resetter = await Factory.AddUserAsync("alerts-by-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var member = await Factory.AddUserAsync("alerts-member-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await ScanAsync();

        foreach (var user in new[] { member, admin })
        {
            var by = themselves is null ? null : themselves.Value ? user : resetter;
            await Factory.UpdateAsync(async db =>
            {
                db.AuditLog.Add(new AuditEntry
                {
                    Time = Now, UserId = by?.Id, Username = by?.Username ?? through, Via = by is null ? null : through, Action = action,
                    Detail = string.Format(System.Globalization.CultureInfo.InvariantCulture, detail, user.Id).Replace("'x'", $"'{user.Username}'", StringComparison.Ordinal),
                });
                await db.SaveChangesAsync(Ct);
            });
        }

        var raised = await ScanAsync();
        if (how is null)
        {
            Assert.DoesNotContain(raised, a => a.Title.StartsWith("Password ", StringComparison.Ordinal));
            return;
        }

        var alert = Assert.Single(raised);
        var set = detail.EndsWith("from Organizr", StringComparison.Ordinal) ? "set again" : "reset";
        Assert.Equal(($"Password {set} for admin {admin.Username}", SecurityEvent.ProtectionOff, false), (alert.Title, alert.Event, alert.Always));
        Assert.StartsWith($"The password of {admin.Username} was {set} {how.Replace("alerts-resetter", resetter.Username, StringComparison.Ordinal)}", alert.Text, StringComparison.Ordinal);
        Assert.Contains($" on {Now.ToString("d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture)}, {Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)} (UTC).", alert.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.1", alert.Text, StringComparison.Ordinal);
        Assert.Null(alert.Address);
    }

    [Fact]
    public async Task An_admin_s_password_reset_follows_the_switch_and_the_limit()
    {
        await UseSettingsAsync(s => s.ProtectionOff = false);
        var admin = await Factory.AddUserAsync("alerts-reset-switch", GroupLevels.Admin);
        await ScanAsync();
        await ResetAsync();
        Assert.Empty(await ScanAsync());

        await UseSettingsAsync();
        await ResetAsync();
        Assert.Single(await ScanAsync(), a => a.Title == "Password reset for admin alerts-reset-switch");
        await ResetAsync();
        Assert.DoesNotContain(await ScanAsync(), a => a.Title == "Password reset for admin alerts-reset-switch");

        Task ResetAsync() => AuditAsync("user.password-reset", $"User {admin.Id} 'alerts-reset-switch'", null);
    }

    [Fact]
    public async Task Another_way_or_person_to_reset_an_admin_s_password_is_told_at_once()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-reset-ways", GroupLevels.Admin);
        var one = await Factory.AddUserAsync("alerts-ways-one", GroupLevels.Admin);
        var two = await Factory.AddUserAsync("alerts-ways-two", GroupLevels.Admin);
        await ScanAsync();

        (string Action, string After, User? By, string? Via)[] ways =
        [
            ("user.password_reset", ": password; reset with an emailed link", admin, null),
            ("user.password-reset", "", one, null), ("user.password-reset", "", two, null),
            ("user.password-reset", "", one, "api:12"), ("user.password-reset", "", one, "api:13"), ("user.password-reset", "", two, "mcp:12"),
            ("user.password-reset", "", null, "command line"), ("user.update", ": password", null, "Organizr API"),
            ("user.update", ": password, from Organizr", one, null),
        ];
        foreach (var way in ways)
        {
            await ResetAsync(way);
            Assert.Single(await ScanAsync(), a => a.Account == admin.Username);
            await ResetAsync(way);
            Assert.DoesNotContain(await ScanAsync(), a => a.Account == admin.Username);
        }

        Task ResetAsync((string Action, string After, User? By, string? Via) way) => Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = Now, UserId = way.By?.Id, Username = way.By?.Username ?? way.Via, Via = way.By is null ? null : way.Via, Action = way.Action,
                Detail = $"User {admin.Id} 'alerts-reset-ways'{way.After}",
            });
            await db.SaveChangesAsync(Ct);
        });
    }

    [Fact]
    public async Task Each_reset_of_an_admin_s_password_is_told_once()
    {
        await UseSettingsAsync();
        var first = await Factory.AddUserAsync("alerts-told-a", GroupLevels.User);
        var same = await Factory.AddUserAsync("alerts-told-b", GroupLevels.User);
        var higher = await Factory.AddUserAsync("alerts-told-c", GroupLevels.CoAdmin);
        var imported = await Factory.AddUserAsync("alerts-told-d", GroupLevels.CoAdmin);
        await ScanAsync();

        await SetGroupAsync(first, GroupLevels.Admin, "alerts-actor");
        await AuditAsync("user.password-reset", $"User {first.Id} 'alerts-told-a'", null);
        foreach (var (user, changed) in new[] { (same, "group 4 to 0, password"), (higher, "group 1 to 0, password"), (imported, "password, group 1 to 0, from Organizr") })
        {
            await Factory.UpdateAsync(async db =>
            {
                (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).GroupId = GroupLevels.Admin;
                await db.SaveChangesAsync(Ct);
            });
            await AuditAsync("user.update", $"User {user.Id} '{user.Username}': {changed}", null);
        }

        var raised = await ScanAsync();
        Assert.Single(raised, a => a.Title == "Password reset for admin alerts-told-a");
        Assert.DoesNotContain(PasswordReset, Assert.Single(raised, a => a.Title == "alerts-told-a is now an Admin").Text, StringComparison.Ordinal);
        foreach (var name in new[] { "alerts-told-b", "alerts-told-c", "alerts-told-d" })
        {
            Assert.Contains(name == "alerts-told-d" ? "Its password was set again by an import" : PasswordReset,
                Assert.Single(raised, a => a.Account == name).Text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_second_step_that_is_on_again_is_said_to_be(bool themselves)
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-again-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await ScanAsync();
        await (themselves ? AuditAsync("user.2fa.off", null, user) : AuditAsync("user.2fa.reset", $"two-factor sign-in turned off for user {user.Id}", null));
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), Totp.NewSecret(), Ct);
        }

        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");
        var text = Assert.Single(await ScanAsync(), a => a.Title == $"{user.Username} is now an Admin").Text;
        Assert.Contains($" {(themselves ? SecondStepOff : SecondStepReset)} on ", text, StringComparison.Ordinal);
        Assert.Contains(", and it's on again now: check that ", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_step_turned_off_by_themselves_later_doesn_t_hide_a_reset()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-both-steps", GroupLevels.User);
        await ScanAsync();
        await AuditAsync("user.2fa.reset", $"two-factor sign-in turned off for user {user.Id}", null);
        await AuditAsync("user.2fa.off", null, user);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");

        var alert = Assert.Single(await ScanAsync(), a => a.Title == "alerts-both-steps is now an Admin");
        Assert.Contains($" {SecondStepReset} on ", alert.Text, StringComparison.Ordinal);
        Assert.Contains($" {SecondStepOff} on ", alert.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("on again now", alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deleted_account_whose_name_only_starts_the_same_isn_t_named()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-same-start", GroupLevels.User);
        await ScanAsync();
        await AuditAsync("user.create", "User 99997 'alerts-same-start': x' registered", null);
        await AuditAsync("user.delete", "User 99997 'alerts-same-start': x'", null);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");

        Assert.DoesNotContain("was deleted", Assert.Single(await ScanAsync(), a => a.Title == "alerts-same-start is now an Admin").Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("user.update", "User {0} 'Alerts-Old-{0}': password")]
    [InlineData("user.attributes", "User {0} 'Alerts-Old-{0}': username from SHIP; was 'y; was 'z'")]
    [InlineData("user.attributes", "User {0} 'Alerts-Old-{0}': email from Sam's sign-in")]
    public async Task A_deleted_account_counts_by_the_name_it_had_before(string action, string detail)
    {
        await UseSettingsAsync();
        // Of its own, as the log stays for the next case.
        var gone = Random.Shared.Next(1_000_000, int.MaxValue);
        var user = await Factory.AddUserAsync($"alerts-old-{gone}", GroupLevels.User);
        await ScanAsync();
        await AuditAsync(action, string.Format(System.Globalization.CultureInfo.InvariantCulture, detail, gone), null);
        await AuditAsync("user.update", $"User {gone} 'alerts-renamed': username", null);
        await AuditAsync("user.delete", $"User {gone} 'alerts-renamed'", null);
        await SetGroupAsync(user, GroupLevels.Admin, "alerts-actor");

        var alert = Assert.Single(await ScanAsync(), a => a.Title == $"alerts-old-{gone} is now an Admin");
        Assert.Contains("Another account with this user name was deleted on ", alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_admin_s_address_that_was_removed_is_called_that()
    {
        await UseSettingsAsync();
        var first = await Factory.AddUserAsync("alerts-cleared-a", GroupLevels.Admin);
        var second = await Factory.AddUserAsync("alerts-cleared-b", GroupLevels.Admin);
        await ChangeEmailsAsync([first.Id, second.Id], new(7, "alerts-clearer"), "before");
        await ScanAsync();
        await ClearAsync(first.Id);

        var alert = Assert.Single(await ScanAsync(), a => a.Title == "Email address removed for admin alerts-cleared-a");
        Assert.StartsWith("alerts-clearer removed the email address of alerts-cleared-a. The account has no email address any more", alert.Text, StringComparison.Ordinal);

        await ChangeEmailsAsync([first.Id], new(7, "alerts-clearer"), "after");
        await ClearAsync(second.Id);
        var both = Assert.Single(await ScanAsync(), a => a.Title == "Email addresses changed for 2 admins");
        Assert.Contains("go to the new ones now, but alerts-cleared-b has no email address any more.", both.Text, StringComparison.Ordinal);

        Task ClearAsync(int id) => Factory.UpdateAsync(async db =>
        {
            db.AccountsChangedBy = new(7, "alerts-clearer");
            (await db.Users.SingleAsync(u => u.Id == id, Ct)).Email = null;
            await db.SaveChangesAsync(Ct);
        });
    }

    [Fact]
    public async Task Changes_undone_before_the_next_look_still_alert_from_the_audit_entries()
    {
        await UseSettingsAsync();
        var demoted = await Factory.AddUserAsync("alerts-undo-demoted", GroupLevels.User);
        var deleted = await Factory.AddUserAsync("alerts-undo-deleted", GroupLevels.User);
        var admin = await Factory.AddUserAsync("alerts-undo-admin", GroupLevels.Admin);
        await StoreAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
        await AuditAsync("gate.proxy", "Built-in gate on, 0 LAN network(s)", admin);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        // Between two looks: the gate off and on again, one account made an Admin and back, another made an Admin and deleted.
        await AuditAsync("gate.proxy", "Built-in gate off, 0 LAN network(s)", admin);
        await AuditAsync("gate.proxy", "Built-in gate on, 0 LAN network(s)", admin);
        await SetGroupAsync(demoted, GroupLevels.Admin, "alerts-undo-admin");
        await SetGroupAsync(demoted, GroupLevels.User, "alerts-undo-admin");
        await SetGroupAsync(deleted, GroupLevels.CoAdmin, "alerts-undo-admin");
        await Factory.UpdateAsync(async db =>
        {
            db.Users.Remove(await db.Users.SingleAsync(u => u.Id == deleted.Id, Ct));
            db.AuditLog.Add(new AuditEntry { Time = Now, Username = "alerts-undo-admin", Action = "user.delete", Detail = $"User {deleted.Id} 'alerts-undo-deleted'" });
            await db.SaveChangesAsync(Ct);
        });

        var raised = await ScanAsync();

        Assert.Single(raised, a => a.Title == "Built-in gate switched off");
        Assert.Single(raised, a => a.Title == "alerts-undo-demoted is now an Admin");
        Assert.Single(raised, a => a.Title == "alerts-undo-deleted is now a Co-Admin");
        Assert.Empty(await ScanAsync());
    }

    [Fact]
    public async Task A_delivered_alert_is_not_sent_again_after_an_unclean_stop()
    {
        await UseWebhookAsync();
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        var sender = Factory.Services.GetRequiredService<SecurityAlertSender>();

        await AuditAsync("import.organizr", "3 users", null);
        var alert = Assert.Single(await ScanAsync(), a => a.ThrottleKey == "import");
        await sender.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        // The next look, with nothing new to report, notes that the delivery finished.
        await ScanAsync();

        // Killed: no StopAsync, so only what the looks saved survives.
        var restartedSender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle(), restartedSender);
        await restarted.ScanAsync(Ct);

        Assert.DoesNotContain(restartedSender.Pending(), a => a.Id == alert.Id);
        restartedSender.Dispose();
    }

    [Fact]
    public async Task An_admin_who_gets_access_back_through_ship_alerts_like_a_new_one()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-back", GroupLevels.Admin);
        var member = await Factory.AddUserAsync("eve': enabled, from SHIP; in group 0", GroupLevels.User);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();
        // Past that first look's own alert about a new Admin.
        _fixture.Clock.Advance(TimeSpan.FromDays(1));

        await AuditAsync("user.update", $"User {admin.Id} '{admin.Username}': enabled, from SHIP; in group 0", null);
        await AuditAsync("user.update", $"User {member.Id} '{member.Username}': enabled, from SHIP; in group 4", null);

        Assert.Equal("alerts-back is now an Admin", Assert.Single(await ScanAsync()).Title);
    }

    [Fact]
    public async Task A_crafted_account_name_can_neither_fake_nor_hide_a_group_change()
    {
        await UseSettingsAsync();
        var faker = await Factory.AddUserAsync("mallory': group 4 to 0", GroupLevels.User);
        var hider = await Factory.AddUserAsync("bob group 0 to 4", GroupLevels.User);
        var creator = await Factory.AddUserAsync("eve; in group 0", GroupLevels.User);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        // An edit that changes no group, an account made an Admin and back before the next look, a new ordinary account.
        await AuditAsync("user.update", $"User {faker.Id} '{faker.Username}': email", null);
        await SetGroupAsync(hider, GroupLevels.Admin, "alerts-actor");
        await SetGroupAsync(hider, GroupLevels.User, "alerts-actor");
        await AuditAsync("user.create", $"User {creator.Id} '{creator.Username}'; in group 4", null);

        var raised = await ScanAsync();

        Assert.Equal("bob group 0 to 4 is now an Admin", Assert.Single(raised).Title);
    }

    [Fact]
    public async Task Alerts_waiting_to_retry_count_towards_the_queue_bound()
    {
        await UseWebhookAsync();
        // A receiver that fails at once, and a backoff that doesn't end in this test.
        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services, new SecurityAlertRetry([TimeSpan.FromHours(1)]));
        await sender.StartAsync(Ct);
        _fixture.Respond = request => request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("Bound check", StringComparison.Ordinal)
            ? HttpStatusCode.ServiceUnavailable
            : HttpStatusCode.OK;
        try
        {
            var normal = SecurityAlertSender.Capacity - SecurityAlertSender.Reserved;
            for (var i = 0; i < normal; i++)
            {
                Assert.True(sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, $"Bound check {i}", "Synthetic", Now, $"bound-check:{i}")));
            }

            // Every one of them tried once and now waiting to retry: the queue itself is empty.
            for (var i = 0; i < normal; i++)
            {
                await NextRequestAsync(r => r.Text.Contains("Bound check", StringComparison.Ordinal));
            }

            Assert.False(sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, "Bound check over", "Synthetic", Now, "bound-check-over")));
            Assert.True(sender.TryQueue(new SecurityAlert(SecurityEvent.AppPublic, "Bound check urgent", "Synthetic", Now, "bound-check-urgent")));
            Assert.Equal(1, sender.Checkpoint().HeldBack[SecurityEvent.NewDevice]);
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
            await sender.StopAsync(Ct);
            sender.Dispose();
        }
    }

    // An app made public is the urgent sort without places of its own.
    private SecurityAlert Filler(int i, bool urgent = true, bool always = false) =>
        Filler(i, urgent ? SecurityEvent.AppPublic : SecurityEvent.NewDevice, always);

    private SecurityAlert Filler(int i, SecurityEvent kind, bool always = false) =>
        new(kind, $"Own place check {i}", "Synthetic", Now, $"own-place:{Guid.NewGuid():N}") { Always = always };

    [Fact]
    public async Task Alerts_no_switch_turns_off_have_places_of_their_own_up_to_a_limit()
    {
        await UseWebhookAsync();
        // Not started: nothing leaves the queue.
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        Assert.All(Enumerable.Range(0, SecurityAlertSender.Capacity), i => Assert.True(sender.TryQueue(Filler(i))));
        Assert.False(sender.TryQueue(Filler(-1)));

        // Full for the rest: those that aren't urgent leave some places for the urgent ones.
        const int Ordinary = SecurityAlertSender.OwnCapacity - SecurityAlertSender.OwnReserved;
        Assert.All(Enumerable.Range(0, Ordinary), i => Assert.True(sender.TryQueue(Filler(i, urgent: false, always: true))));
        Assert.False(sender.TryQueue(Filler(-2, urgent: false, always: true)));
        var urgent = Enumerable.Range(0, SecurityAlertSender.OwnReserved).Select(i => Filler(i, always: true)).ToList();
        Assert.All(urgent, alert => Assert.True(sender.TryQueue(alert)));
        // The same one again isn't queued twice.
        Assert.True(sender.TryQueue(urgent[0]));
        Assert.False(sender.TryQueue(Filler(-3, always: true)));

        var (_, pending, heldBack) = sender.Checkpoint();
        Assert.Equal(SecurityAlertSender.Capacity + SecurityAlertSender.OwnCapacity, pending.Count);
        Assert.Equal(3, heldBack.Values.Sum());

        // A restart keeps every one of them, and the limits.
        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        restarted.Restore(pending, heldBack);
        Assert.Equal(pending.Select(a => a.Id).Order(), restarted.Pending().Select(a => a.Id).Order());
        Assert.Equal(heldBack, restarted.Checkpoint().HeldBack);
        Assert.False(restarted.TryQueue(Filler(-4, always: true)));
        Assert.False(restarted.TryQueue(Filler(-5)));
    }

    [Fact]
    public void A_new_admin_has_a_place_when_everything_else_is_full_and_new_admins_leave_the_others_theirs()
    {
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        Assert.All(Enumerable.Range(0, SecurityAlertSender.OwnCapacity + SecurityAlertSender.Capacity), i => Assert.True(sender.TryQueue(Filler(i, SecurityEvent.ProtectionOff, always: i % 2 == 0))));
        Assert.False(sender.TryQueue(Filler(-1, SecurityEvent.ProtectionOff, always: true)));
        Assert.All(Enumerable.Range(0, SecurityAlertSender.NewAdminCapacity), i => Assert.True(sender.TryQueue(Filler(i, SecurityEvent.NewAdmin))));
        Assert.False(sender.TryQueue(Filler(-2, SecurityEvent.NewAdmin)));

        // A restart keeps them all, and the limits.
        var (_, pending, heldBack) = sender.Checkpoint();
        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        restarted.Restore(pending, heldBack);
        Assert.Equal(pending.Select(a => a.Id).Order(), restarted.Pending().Select(a => a.Id).Order());
        Assert.Equal((1, 1), (restarted.Checkpoint().HeldBack[SecurityEvent.ProtectionOff], restarted.Checkpoint().HeldBack[SecurityEvent.NewAdmin]));
        Assert.False(restarted.TryQueue(Filler(-3, SecurityEvent.NewAdmin)));

        // The other way round: as many new admins as fit don't take the places of the rest, also after a restart.
        using var crowd = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        Assert.Equal(SecurityAlertSender.NewAdminCapacity + SecurityAlertSender.Capacity, Enumerable.Range(0, 200).Count(i => crowd.TryQueue(Filler(i, SecurityEvent.NewAdmin))));
        using var after = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        after.Restore(crowd.Pending(), new Dictionary<SecurityEvent, int>());
        Assert.All(Enumerable.Range(0, SecurityAlertSender.OwnCapacity), i => Assert.True(after.TryQueue(Filler(i, SecurityEvent.ProtectionOff))));
    }

    [Theory]
    [InlineData(nameof(SecurityEvent.NewAdmin), true)]
    [InlineData(nameof(SecurityEvent.ProtectionOff), true)]
    [InlineData(nameof(SecurityEvent.BackupRestore), true)]
    [InlineData(nameof(SecurityEvent.AppPublic), false)]
    [InlineData(nameof(SecurityEvent.FailedSignIns), false)]
    public void Alerts_about_gained_power_or_less_protection_fit_when_the_shared_places_are_full(string kind, bool fits)
    {
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        Assert.All(Enumerable.Range(0, SecurityAlertSender.Capacity), i => Assert.True(sender.TryQueue(Filler(i))));

        Assert.Equal(fits, sender.TryQueue(Filler(-1, Enum.Parse<SecurityEvent>(kind)) with { Privileged = true }));
    }

    [Fact]
    public void The_held_back_summary_never_takes_a_place_kept_for_others()
    {
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        sender.Restore(
            [Filler(0, SecurityEvent.NewAdmin) with { ThrottleKey = "held-back" }, Filler(1, SecurityEvent.ProtectionOff) with { ThrottleKey = "held-back" }],
            new Dictionary<SecurityEvent, int>());

        Assert.Equal(SecurityAlertSender.Capacity - 2, Enumerable.Range(0, SecurityAlertSender.Capacity).Count(i => sender.TryQueue(Filler(i))));
        Assert.All(Enumerable.Range(0, SecurityAlertSender.NewAdminCapacity), i => Assert.True(sender.TryQueue(Filler(i, SecurityEvent.NewAdmin))));
        Assert.All(Enumerable.Range(0, SecurityAlertSender.OwnCapacity), i => Assert.True(sender.TryQueue(Filler(i, SecurityEvent.ProtectionOff))));
    }

    [Fact]
    public void Restarts_in_a_row_with_more_alerts_each_time_never_pass_the_limit_or_lose_one()
    {
        using var data = new TempDirectory();
        var path = Path.Combine(data.Path, SecurityAlertState.FileName);
        var raised = 0;
        new SecurityAlertState().Save(path);
        for (var run = 0; run < 5; run++)
        {
            var saved = SecurityAlertState.Load(path)!;
            using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
            sender.Restore(saved.Pending, saved.HeldBack);

            // Every alert that had a place has it again, and nothing was added in front of them.
            var restored = sender.Checkpoint();
            Assert.Equal(saved.Pending.Select(a => a.Id).Order(), restored.Pending.Select(a => a.Id).Order());
            Assert.Equal(saved.HeldBack, restored.HeldBack);

            // More than fits, of every sort, in another order each time.
            for (var i = 0; i < 200; i++)
            {
                var always = (i + run) % 3 == 0;
                sender.TryQueue(i % 5 == 0 ? Filler(i, i % 2 == 0 ? SecurityEvent.NewAdmin : SecurityEvent.ProtectionOff, always && i % 2 == 1)
                    : Filler(i, urgent: (i + run) % 2 == 0, always));
                raised++;
            }

            var (_, pending, heldBack) = sender.Checkpoint();
            Assert.InRange(pending.Count, SecurityAlertSender.Capacity, SecurityAlertSender.Capacity + SecurityAlertSender.OwnCapacity + SecurityAlertSender.NewAdminCapacity);
            Assert.InRange(pending.Count(a => !a.Always && a.Event is SecurityEvent.AppPublic or SecurityEvent.NewDevice), 1, SecurityAlertSender.Capacity);
            Assert.Equal(raised, pending.Sum(a => a.Count) + heldBack.Values.Sum());
            new SecurityAlertState { Pending = pending, HeldBack = heldBack }.Save(path);
        }
    }

    [Fact]
    public void Alerts_queued_before_a_full_state_is_restored_dont_take_it_over_the_limit()
    {
        const int Full = SecurityAlertSender.Capacity + SecurityAlertSender.OwnCapacity;
        var saved = Enumerable.Range(0, Full).Select(i => Filler(i, always: i >= SecurityAlertSender.Capacity)).ToList();
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        // One of the saved ones is already back under its own id (the Logbook does that), and two are new.
        SecurityAlert[] early = [saved[0], Filler(-1), Filler(-2, always: true)];
        Assert.All(early, alert => Assert.True(sender.TryQueue(alert)));

        sender.Restore(saved, new Dictionary<SecurityEvent, int> { [SecurityEvent.NewDevice] = 3 });

        // The two that no longer fit are counted with the rest, not lost, and nothing is there twice.
        var (_, pending, heldBack) = sender.Checkpoint();
        Assert.Equal(Full, pending.Count);
        Assert.Equal(Full, pending.Select(a => a.Id).Distinct().Count());
        Assert.All(early, alert => Assert.Contains(pending, a => a.Id == alert.Id));
        Assert.Equal((3, 2), (heldBack[SecurityEvent.NewDevice], heldBack[SecurityEvent.AppPublic]));
    }

    [Fact]
    public async Task A_full_state_saved_before_these_places_existed_is_restored_whole_and_its_summary_follows_once()
    {
        await UseWebhookAsync();
        using var data = new TempDirectory();
        var path = Path.Combine(data.Path, SecurityAlertState.FileName);
        // As that version wrote it: 80 ordinary alerts, 20 urgent ones (some that no switch turns off), and 7 that didn't fit.
        var alerts = Enumerable.Range(0, SecurityAlertSender.Capacity).Select(i => $$"""
            {"event":{{(int)(i < 80 ? SecurityEvent.NewDevice : SecurityEvent.ProtectionOff)}},"title":"Saved {{i}}","text":"Synthetic","time":"2026-12-01T10:00:00Z",
             "throttleKey":"saved:{{i}}","account":null,"address":null,"id":"{{Guid.NewGuid()}}","count":1,"privileged":false,"always":{{(i >= 90 ? "true" : "false")}},"subjects":[],"nameAgain":false}
            """);
        await File.WriteAllTextAsync(path, $$"""{"auditCursor":5,"admins":{},"adminNames":{},"gateOn":false,"tls":{},"pending":[{{string.Join(',', alerts)}}],"heldBack":{"NewDevice":7} }""", Ct);
        var saved = SecurityAlertState.Load(path)!;
        // Not started: nothing leaves the queue unless the test delivers it.
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);

        sender.Restore(saved.Pending, saved.HeldBack);

        Assert.Equal(SecurityAlertSender.Capacity, saved.Pending.Count);
        Assert.Equal(saved.Pending.Select(a => a.Id).Order(), sender.Pending().Select(a => a.Id).Order());
        Assert.Equal(7, sender.Checkpoint().HeldBack[SecurityEvent.NewDevice]);

        // The 20 urgent ones use their own places now, so one of the others makes room for the summary.
        await sender.DeliverAsync(saved.Pending[0], Ct);

        Assert.Equal(7, Assert.Single(sender.Pending(), a => a.ThrottleKey == "held-back").Count);
        Assert.Empty(sender.Checkpoint().HeldBack);
    }

    [Fact]
    public async Task An_alert_no_switch_turns_off_gets_through_while_another_channel_is_stuck_with_a_full_queue()
    {
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var smtp = new SelfService.FakeSmtpServer { Hang = hang.Task };
        await UseWebhookAndMailAsync(smtp, "alerts-own-place");
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        await sender.StartAsync(Ct);
        try
        {
            Assert.All(Enumerable.Range(0, SecurityAlertSender.Capacity), i => Assert.True(sender.TryQueue(Filler(i))));
            Assert.False(sender.TryQueue(Filler(-1)));
            var alert = Filler(0, always: true) with { Title = $"Own place through {Guid.NewGuid():N}" };

            Assert.True(sender.TryQueue(alert));

            await NextRequestAsync(r => r.Text.Contains(alert.Title, StringComparison.Ordinal));
            Assert.Contains(sender.Pending(), a => a.Id == alert.Id);
        }
        finally
        {
            smtp.Hang = null;
            hang.SetResult();
            await sender.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task The_held_back_summary_goes_out_as_soon_as_pending_work_finishes()
    {
        await UseWebhookAsync();
        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        await sender.StartAsync(Ct);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fixture.Hold = hold.Task;
        try
        {
            for (var i = 0; i < SecurityAlertSender.Capacity - SecurityAlertSender.Reserved; i++)
            {
                Assert.True(sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, $"Finish flush check {i}", "Synthetic", Now, $"finish-flush:{i}")));
            }

            Assert.False(sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, "Finish flush over", "Synthetic", Now, "finish-flush-over")));
        }
        finally
        {
            _fixture.Hold = null;
            hold.SetResult();
        }

        // Nothing new is queued: the deliveries finishing make the room, and the summary follows.
        var summary = await NextRequestAsync(r => r.Text.Contains("security alerts held back", StringComparison.Ordinal));
        Assert.Contains("\"count\":1", summary.Text, StringComparison.Ordinal);
        await sender.StopAsync(Ct);
        sender.Dispose();
    }

    [Fact]
    public async Task An_admin_who_stops_being_one_gets_no_retry()
    {
        var demoted = await Factory.AddUserAsync("alerts-retry-demoted", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == demoted.Id, Ct)).Email = "retry-demoted@example.test";
            await db.SaveChangesAsync(Ct);
        });
        var refusals = 0;
        await using var smtp = new SelfService.FakeSmtpServer
        {
            RefuseRecipient = to =>
            {
                if (to != "retry-demoted@example.test")
                {
                    return false;
                }

                // The first try is refused, and the account is made an ordinary user before the retry.
                if (Interlocked.Increment(ref refusals) == 1)
                {
                    Factory.UpdateAsync(async db =>
                    {
                        (await db.Users.SingleAsync(u => u.Id == demoted.Id)).GroupId = GroupLevels.User;
                        await db.SaveChangesAsync();
                    }).GetAwaiter().GetResult();
                }

                return true;
            },
        };
        await StoreAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = HomePort.Web.Mail.MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        });
        await UseSettingsAsync(s => s.Email = new() { Enabled = true, UserIds = [demoted.Id] });

        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Recipient recheck", "Synthetic", Now, "recipient-recheck");
        await DeliverWithOwnSenderAsync(alert);

        // Counted by this alert's own delivery: another alert still on its way could take the refusal that demotes.
        var row = await ReadDbAsync(db => db.SecurityAlertDeliveries.SingleAsync(d => d.AlertId == alert.Id, Ct));
        Assert.False(row.Delivered);
        Assert.InRange(row.Attempts, 0, 1);
        Assert.Equal("Not sent: r***@example.test is no longer an Admin to email", row.Detail);
    }

    [Fact]
    public async Task Email_cannot_be_saved_on_when_none_of_the_chosen_accounts_is_an_admin()
    {
        await UseSettingsAsync();
        // Kept secrets are checked again before the email rule: another test may have left a LAN webhook address or an
        // ntfy topic stored. Only the email rule is under test here.
        foreach (var name in new[] { SecurityAlertSettings.WebhookUrlName, SecurityAlertSettings.NtfyTopicName, SecurityAlertSettings.NtfyTokenName })
        {
            await ClearSecretAsync(name);
        }

        var admin = await SignedInAdminAsync("alerts-email-choice", GroupLevels.Admin);
        var member = await Factory.AddUserAsync("alerts-email-member", GroupLevels.User);

        var error = await SaveAsync(admin, s => s.Email = new() { Enabled = true, UserIds = [member.Id] }, Kept);

        Assert.Equal("Choose at least one admin to email.", error!.Message);
        Assert.False((await ReadSettingsAsync()).Email.Enabled);
    }

    [Fact]
    public async Task Weaker_tls_saved_and_put_back_between_two_looks_still_alerts()
    {
        await UseSettingsAsync();
        var admin = await SignedInAdminAsync("alerts-tls-admin", GroupLevels.Admin);
        Assert.Null(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { Url = "https://jf-tls.example.test" }, string.Empty, Confirmed.Settings(Scopes, admin), Ct));
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        Assert.Null(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { Url = "http://jf-tls.example.test" }, string.Empty, Confirmed.Settings(Scopes, admin), Ct));
        Assert.Null(await SsoAdmin.SaveJellyfinAsync(Scopes, admin, new JellyfinSsoSettings { Url = "https://jf-tls.example.test" }, string.Empty, Confirmed.Settings(Scopes, admin), Ct));

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal("Jellyfin sign-on: TLS check weakened", alert.Title);
        Assert.StartsWith("alerts-tls-admin saved the Jellyfin sign-on settings", alert.Text, StringComparison.Ordinal);
        // The entry names the section only, never a value.
        var entry = Assert.Single(await EntriesAsync(TlsChanges.Action), e => e.UserId == admin.Id);
        Assert.Equal("sso.jellyfin: TLS or its certificate check weakened", entry.Detail);
    }

    [Fact]
    public async Task Lockouts_and_two_factor_changes_are_judged_by_the_role_at_the_time()
    {
        await UseSettingsAsync();
        var brief = await Factory.AddUserAsync("alerts-brief-admin", GroupLevels.User);
        var gone = await Factory.AddUserAsync("alerts-gone-admin", GroupLevels.Admin);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        // Between two looks: an account made an Admin, locked out and made a user again; an admin's two-factor sign-in
        // reset, then the admin deleted.
        await SetGroupAsync(brief, GroupLevels.Admin, "alerts-actor");
        await AuditAsync(AuditAlerts.LockoutAction, $"ip=192.0.2.80 {AuditAlerts.LockedAccount}", brief);
        await SetGroupAsync(brief, GroupLevels.User, "alerts-actor");
        await AuditAsync("user.2fa.reset", $"two-factor sign-in turned off for user {gone.Id}", null);
        await Factory.UpdateAsync(async db =>
        {
            db.Users.Remove(await db.Users.SingleAsync(u => u.Id == gone.Id, Ct));
            db.AuditLog.Add(new AuditEntry { Time = Now, Username = "alerts-actor", Action = "user.delete", Detail = $"User {gone.Id} 'alerts-gone-admin'" });
            await db.SaveChangesAsync(Ct);
        });

        var raised = await ScanAsync();

        var lockout = Assert.Single(raised, a => a.Event == SecurityEvent.FailedSignIns);
        Assert.Equal("Sign-in locked for admin alerts-brief-admin", lockout.Title);
        Assert.True(SecurityAlertSender.IsUrgent(lockout));
        Assert.Single(raised, a => a.Title == "Two-factor sign-in turned off for admin alerts-gone-admin");
    }

    [Fact]
    public async Task After_a_restart_only_the_channels_not_done_yet_are_sent()
    {
        const string ntfyHost = "ntfy-resume.example.test";
        await UseWebhookAsync(s => s.Ntfy = new() { Enabled = true, Server = $"https://{ntfyHost}" });
        await SetSecretAsync(SecurityAlertSettings.NtfyTopicName, "resume-topic-synthetic");
        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Resume check", "Synthetic", Now, "resume-check");
        var webhookSends = 0;
        var ntfyDown = true;
        _fixture.Respond = request =>
        {
            if (!request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("Resume check", StringComparison.Ordinal))
            {
                return HttpStatusCode.OK;
            }

            if (request.RequestUri!.Host == ntfyHost)
            {
                return Volatile.Read(ref ntfyDown) ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK;
            }

            Interlocked.Increment(ref webhookSends);
            return HttpStatusCode.OK;
        };
        try
        {
            // The first run: the webhook takes it, ntfy fails and waits for a retry that doesn't come before the stop.
            var first = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services, new SecurityAlertRetry([TimeSpan.FromHours(1)]));
            await first.StartAsync(Ct);
            Assert.True(first.TryQueue(alert));
            await WaitUntilAsync(() => ReadDbAsync(db => db.SecurityAlertDeliveries.AnyAsync(d => d.AlertId == alert.Id && d.Target == "webhook" && d.Delivered, Ct)));
            await NextRequestAsync(r => r.Uri.Host == ntfyHost && r.Text.Contains("Resume check", StringComparison.Ordinal));
            Assert.Contains(first.Pending(), a => a.Id == alert.Id);
            await first.StopAsync(Ct);
            first.Dispose();

            // The next run takes the alert up from the checkpoint and only sends what wasn't done.
            Volatile.Write(ref ntfyDown, false);
            var second = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
            await second.StartAsync(Ct);
            second.Restore([alert], new Dictionary<SecurityEvent, int>());
            await second.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromMinutes(2), Ct);
            await second.StopAsync(Ct);
            second.Dispose();
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
        }

        Assert.Equal(1, webhookSends);
        var rows = await ReadDbAsync(db => db.SecurityAlertDeliveries.Where(d => d.AlertId == alert.Id).ToListAsync(Ct));
        Assert.Equal(["ntfy", "webhook"], rows.Select(d => d.Target).Order());
        Assert.All(rows, row => Assert.True(row.Delivered));
    }

    [Fact]
    public async Task A_delivery_whose_settings_cannot_be_read_stays_pending_and_is_prepared_again()
    {
        await UseWebhookAsync();
        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(
            Factory.Services, TimeProvider.System, new SecurityAlertRetry([TimeSpan.Zero]) { Recover = TimeSpan.FromMilliseconds(50) });
        await sender.StartAsync(Ct);
        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Prepare again check", "Synthetic", Now, "prepare-again-check");
        try
        {
            await Factory.UpdateAsync(async db =>
            {
                (await db.Settings.SingleAsync(s => s.Name == SecurityAlertSettings.Section, Ct)).Json = "{damaged";
                await db.SaveChangesAsync(Ct);
            });
            Assert.True(sender.TryQueue(alert));
            await Task.Delay(300, Ct);
            Assert.Contains(sender.Pending(), a => a.Id == alert.Id);

            await UseWebhookAsync();
            await NextRequestAsync(r => r.Text.Contains("Prepare again check", StringComparison.Ordinal));
            await sender.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        }
        finally
        {
            await UseWebhookAsync();
            await sender.StopAsync(Ct);
            sender.Dispose();
        }
    }

    [Fact]
    public async Task A_delivery_whose_outcome_cannot_be_recorded_is_recorded_later_and_never_sent_again()
    {
        await UseWebhookAsync();
        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(
            Factory.Services, TimeProvider.System, new SecurityAlertRetry([TimeSpan.Zero]) { Recover = TimeSpan.FromMilliseconds(50) });
        await sender.StartAsync(Ct);
        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Record later check", "Synthetic", Now, "record-later-check");
        var sends = 0;
        // The deliveries table goes away while the webhook answers, so the outcome can't be written for a while.
        _fixture.Respond = request =>
        {
            if (request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("Record later check", StringComparison.Ordinal) &&
                Interlocked.Increment(ref sends) == 1)
            {
                Factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE \"SecurityAlertDeliveries\" RENAME TO \"SecurityAlertDeliveriesAside\"", Ct)).GetAwaiter().GetResult();
            }

            return HttpStatusCode.OK;
        };
        try
        {
            Assert.True(sender.TryQueue(alert));
            await NextRequestAsync(r => r.Text.Contains("Record later check", StringComparison.Ordinal));
            await Task.Delay(300, Ct);
            Assert.Contains(sender.Pending(), a => a.Id == alert.Id);
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
            await Factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE \"SecurityAlertDeliveriesAside\" RENAME TO \"SecurityAlertDeliveries\"", Ct));
        }

        await sender.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        await sender.StopAsync(Ct);
        sender.Dispose();
        Assert.Equal(1, sends);
        var row = await ReadDbAsync(db => db.SecurityAlertDeliveries.SingleAsync(d => d.AlertId == alert.Id, Ct));
        Assert.True(row.Delivered);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public async Task While_catching_up_the_throttle_windows_end_by_the_entries_own_times()
    {
        await UseSettingsAsync();
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        // Two imports five minutes apart, half an hour ago, a full batch of other entries between them.
        var then = Now.AddMinutes(-30);
        await Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = then, Action = "import.organizr", Detail = "1 users" });
            for (var i = 0; i < SecurityAlertWatcher.BatchSize; i++)
            {
                db.AuditLog.Add(new AuditEntry { Time = then, Action = "tab.update", Detail = "Tab 1 'Filler'" });
            }

            db.AuditLog.Add(new AuditEntry { Time = then.AddMinutes(5), Action = "import.organizr", Detail = "1 users" });
            await db.SaveChangesAsync(Ct);
        });

        var raised = (await ScanAsync()).Concat(await ScanAsync()).ToList();

        Assert.Single(raised, a => a.Title == "Organizr import run");
    }

    [Fact]
    public async Task Failed_sign_ins_either_side_of_a_restart_still_add_up()
    {
        await UseSettingsAsync(s => s.FailedSignInCount = 3);
        var user = await Factory.AddUserAsync("alerts-restart-failures", GroupLevels.User);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();
        await AuditAsync("signin.failed", "ip=203.0.113.88", user);
        await AuditAsync("signin.failed", "ip=203.0.113.88", user);
        Assert.DoesNotContain(await ScanAsync(), a => a.Account == user.Username);

        await Watcher.StopAsync(Ct);
        await AuditAsync("signin.failed", "ip=203.0.113.88", user);
        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle());

        var alert = Assert.Single(await restarted.ScanAsync(Ct), a => a.Account == user.Username);
        Assert.Equal("3 failed sign-ins for alerts-restart-failures", alert.Title);
    }
    [Fact]
    public async Task A_role_given_more_than_a_day_before_a_long_stop_still_counts_for_what_follows()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-old-promotion", GroupLevels.User);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        // Made an Admin two days ago (too old to alert on), locked out just now.
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == user.Id, Ct)).GroupId = GroupLevels.Admin;
            db.AuditLog.Add(new AuditEntry
            {
                Time = Now.AddDays(-2), Username = "alerts-actor", Action = "user.update",
                Detail = $"User {user.Id} '{user.Username}': group {GroupLevels.User} to {GroupLevels.Admin}",
            });
            await db.SaveChangesAsync(Ct);
        });
        await AuditAsync(AuditAlerts.LockoutAction, $"ip=192.0.2.81 {AuditAlerts.LockedAccount}", user);

        var raised = await ScanAsync();

        Assert.Equal("Sign-in locked for admin alerts-old-promotion", Assert.Single(raised).Title);
    }

    [Fact]
    public async Task Failures_while_an_admin_stay_an_admins_alert_after_a_demotion_in_the_same_look()
    {
        await UseSettingsAsync(s => s.FailedSignInCount = 2);
        var admin = await Factory.AddUserAsync("alerts-demoted-mid-look", GroupLevels.Admin);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        await AuditAsync("signin.failed", "ip=192.0.2.82", admin);
        await AuditAsync("signin.failed", "ip=192.0.2.82", admin);
        await SetGroupAsync(admin, GroupLevels.User, "alerts-actor");
        await AuditAsync("signin.failed", "ip=192.0.2.82", admin);

        var alert = Assert.Single(await ScanAsync(), a => a.Event == SecurityEvent.FailedSignIns);

        Assert.True(alert.Privileged);
        Assert.Equal("2 failed sign-ins for admin alerts-demoted-mid-look", alert.Title);
    }

    [Fact]
    public async Task A_group_a_sign_in_mapping_gave_alerts_from_its_entry()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-mapped-admin", GroupLevels.User);
        await ScanAsync();

        // Made an Admin by a single sign-on group mapping, and back, before the next look.
        await Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(HomePort.Web.Admin.AdminAudit.MappedGroup(user, GroupLevels.User, GroupLevels.Admin, "keycloak group mapping", Now));
            db.AuditLog.Add(HomePort.Web.Admin.AdminAudit.MappedGroup(user, GroupLevels.Admin, GroupLevels.User, "keycloak group mapping", Now));
            await db.SaveChangesAsync(Ct);
        });

        var alert = Assert.Single(await ScanAsync());

        Assert.Equal("alerts-mapped-admin is now an Admin", alert.Title);
        Assert.Contains("HomePort made the change", alert.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_whose_session_cannot_be_read_is_skipped_not_called_a_new_device()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-no-session", GroupLevels.Admin);
        await AddSessionAsync(admin, FirefoxOnWindows, "203.0.113.5", Now.AddDays(-3));
        await ScanAsync();
        await SignInAsync(admin, FirefoxOnWindows, "203.0.113.6");
        Assert.Empty(await ScanAsync());

        // From before entries named their session, and one whose session was deleted since.
        await AuditAsync("signin.ok", "method=local ip=198.51.100.9", admin);
        await AuditAsync("signin.ok", "method=local ip=198.51.100.9", admin, "no-such-session");

        Assert.Empty(await ScanAsync());
        Assert.Equal(1, await ReadDbAsync(db => db.KnownDevices.CountAsync(d => d.UserId == admin.Id, Ct)));
    }

    [Fact]
    public async Task While_catching_up_the_roles_follow_the_entries_not_the_database_as_it_is_now()
    {
        await UseSettingsAsync();
        var user = await Factory.AddUserAsync("alerts-batch-role", GroupLevels.User);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        // A promotion, a full batch later a lockout, then a demotion: the database already says "user".
        await Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry
            {
                Time = Now, Username = "alerts-actor", Action = "user.update",
                Detail = $"User {user.Id} '{user.Username}': group {GroupLevels.User} to {GroupLevels.Admin}",
            });
            for (var i = 0; i < SecurityAlertWatcher.BatchSize; i++)
            {
                db.AuditLog.Add(new AuditEntry { Time = Now, Action = "tab.update", Detail = "Tab 1 'Filler'" });
            }

            db.AuditLog.Add(new AuditEntry { Time = Now, UserId = user.Id, Username = user.Username, Action = AuditAlerts.LockoutAction, Detail = $"ip=192.0.2.83 {AuditAlerts.LockedAccount}" });
            db.AuditLog.Add(new AuditEntry
            {
                Time = Now, Username = "alerts-actor", Action = "user.update",
                Detail = $"User {user.Id} '{user.Username}': group {GroupLevels.Admin} to {GroupLevels.User}",
            });
            await db.SaveChangesAsync(Ct);
        });

        var raised = (await ScanAsync()).Concat(await ScanAsync()).ToList();

        Assert.Equal("Sign-in locked for admin alerts-batch-role", Assert.Single(raised, a => a.Event == SecurityEvent.FailedSignIns).Title);
    }

    [Fact]
    public async Task Failures_before_a_restart_all_count_however_many_others_came_after_them()
    {
        await UseSettingsAsync(s => s.FailedSignInCount = 3);
        var user = await Factory.AddUserAsync("alerts-recount-all", GroupLevels.User);
        _fixture.Clock.Advance(SecurityAlertThrottle.Window + TimeSpan.FromMinutes(1));
        await ScanAsync();

        // Two of the account's failures, then more than ten thousand from a few addresses, all inside the window.
        await AuditAsync("signin.failed", "ip=203.0.113.90", user);
        await AuditAsync("signin.failed", "ip=203.0.113.90", user);
        await Factory.UpdateAsync(async db =>
        {
            for (var i = 0; i < 10_050; i++)
            {
                db.AuditLog.Add(new AuditEntry { Time = Now, Action = "signin.failed", Detail = $"ip=198.18.9.{i % 10}" });
            }

            await db.SaveChangesAsync(Ct);
        });
        for (var i = 0; i < 25; i++)
        {
            await ScanAsync();
        }

        await Watcher.StopAsync(Ct);
        await AuditAsync("signin.failed", "ip=203.0.113.90", user);
        using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle());

        var alert = Assert.Single(await restarted.ScanAsync(Ct), a => a.Account == user.Username);
        Assert.Equal("3 failed sign-ins for alerts-recount-all", alert.Title);
    }
    [Fact]
    public async Task A_start_that_fails_while_recounting_never_counts_a_failure_twice()
    {
        await UseSettingsAsync(s => s.FailedSignInCount = 4);
        var user = await Factory.AddUserAsync("alerts-recount-once", GroupLevels.User);
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        // The account's two failures in the first page, more than a page of others after them, then an entry whose time
        // can't be read, in a later page.
        await AuditAsync("signin.failed", "ip=203.0.113.91", user);
        await AuditAsync("signin.failed", "ip=203.0.113.91", user);
        await Factory.UpdateAsync(async db =>
        {
            for (var i = 0; i < 1_100; i++)
            {
                db.AuditLog.Add(new AuditEntry { Time = Now, Action = "signin.failed", Detail = $"ip=198.18.11.{i % 10}" });
            }

            await db.SaveChangesAsync(Ct);
        });
        for (var i = 0; i < 5; i++)
        {
            await ScanAsync();
        }

        await Watcher.StopAsync(Ct);
        var statePath = Path.Combine(Factory.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>().ResolvedDataPath, SecurityAlertState.FileName);
        await Factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"AuditLog\" (\"Time\", \"Action\", \"Detail\") VALUES ('not a time', 'signin.failed', 'ip=198.18.12.1')", Ct));
        await AuditAsync("tab.update", "Tab 1 'Filler'", null);
        // The last run got past both (as if it read them before the damage).
        var state = SecurityAlertState.Load(statePath)!;
        state.AuditCursor = await ReadDbAsync(db => db.AuditLog.MaxAsync(a => a.Id, Ct));
        state.Save(statePath);
        try
        {
            using var restarted = ActivatorUtilities.CreateInstance<SecurityAlertWatcher>(Factory.Services, new SecurityAlertThrottle());
            await Assert.ThrowsAnyAsync<Exception>(() => restarted.ScanAsync(Ct));
            await Factory.UpdateAsync(db => db.AuditLog.Where(a => a.Detail == "ip=198.18.12.1").ExecuteDeleteAsync(Ct));

            // Counted once on the start that works: two before, one more is three, the fourth alerts.
            await AuditAsync("signin.failed", "ip=203.0.113.91", user);
            Assert.DoesNotContain(await restarted.ScanAsync(Ct), a => a.Account == user.Username);
            await AuditAsync("signin.failed", "ip=203.0.113.91", user);
            Assert.Equal("4 failed sign-ins for alerts-recount-once", Assert.Single(await restarted.ScanAsync(Ct), a => a.Account == user.Username).Title);
        }
        finally
        {
            await Factory.UpdateAsync(db => db.AuditLog.Where(a => a.Detail == "ip=198.18.12.1").ExecuteDeleteAsync(Ct));
        }
    }
    [Fact]
    public async Task A_held_back_restore_keeps_its_summary_urgent()
    {
        await UseWebhookAsync();
        // Not started: nothing leaves the queue unless the test delivers it.
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        var full = Enumerable.Range(0, SecurityAlertSender.OwnCapacity + SecurityAlertSender.Capacity)
            .Select(i => new SecurityAlert(SecurityEvent.ProtectionOff, $"Full queue check {i}", "Synthetic", Now, $"full-queue-check:{i}")).ToList();
        Assert.All(full, alert => Assert.True(sender.TryQueue(alert)));
        Assert.False(sender.TryQueue(new SecurityAlert(SecurityEvent.NewDevice, "Held device", "Synthetic", Now, "held-device")));
        Assert.False(sender.TryQueue(new SecurityAlert(SecurityEvent.BackupRestore, "Held restore", "Synthetic", Now, "held-restore")));

        // Room for ordinary alerts again: the summary goes in.
        foreach (var alert in full.Skip(SecurityAlertSender.OwnCapacity).Take(SecurityAlertSender.Reserved + 1))
        {
            await sender.DeliverAsync(alert, Ct);
        }

        var summary = Assert.Single(sender.Pending(), a => a.ThrottleKey == "held-back");
        Assert.Equal(SecurityEvent.BackupRestore, summary.Event);
        Assert.True(SecurityAlertSender.IsUrgent(summary));
    }

    private IServiceScopeFactory Scopes => Factory.Services.GetRequiredService<IServiceScopeFactory>();

    [Fact]
    public async Task A_staged_and_an_applied_restore_alert_at_once_unless_switched_off()
    {
        await UseSettingsAsync();
        var admin = await Factory.AddUserAsync("alerts-restore-admin", GroupLevels.Admin);
        await ScanAsync();

        await AuditAsync(AuditAlerts.RestoreStagedAction, "Archive made 2026-12-01 10:00 UTC, without the key ring; applies at the next start", admin);
        await AuditAsync(AuditAlerts.RestoreAppliedAction, "Restore r1: archive made 2026-12-01 10:00 UTC, staged by alerts-restore-admin; ...", null);
        // What an admin only looked at, or called off, doesn't alert.
        await AuditAsync("database.restore.preview", "Archive made 2026-12-01 10:00 UTC", admin);
        await AuditAsync("database.restore.cancel", "Staged restore removed", admin);

        var raised = await ScanAsync();
        Assert.Equal(["Backup restore staged", "Database restored from a backup"], raised.Select(a => a.Title));
        Assert.All(raised, a => Assert.True(a.Event == SecurityEvent.BackupRestore && SecurityAlertSender.IsUrgent(a)));
        Assert.StartsWith("alerts-restore-admin staged a restore", raised[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("2026-12-01", string.Concat(raised.Select(a => a.Text)), StringComparison.Ordinal);

        await UseSettingsAsync(s => s.BackupRestore = false);
        await AuditAsync(AuditAlerts.RestoreStagedAction, "Archive made 2026-12-02 10:00 UTC, without the key ring; applies at the next start", admin);
        Assert.Empty(await ScanAsync());
    }

    [Fact]
    public async Task A_gate_with_a_null_network_list_counts_as_switched_off()
    {
        await UseSettingsAsync();
        await StoreAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
        // A window of its own: other tests switch the gate off too.
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await ScanAsync();

        // A hand-edited section the gate itself treats as off (GateConfig), with no entry saying so.
        await Factory.UpdateAsync(async db =>
        {
            (await db.Settings.SingleAsync(s => s.Name == GateSettings.Section, Ct)).Json = """{"proxyEnabled":true,"lanNetworks":null}""";
            await db.SaveChangesAsync(Ct);
        });

        Assert.Equal("Built-in gate switched off", Assert.Single(await ScanAsync()).Title);
        await StoreAsync(GateSettings.Section, new GateSettings());
    }

    [Fact]
    public async Task Email_settings_that_cannot_be_read_wait_and_use_up_no_tries()
    {
        await using var smtp = new SelfService.FakeSmtpServer();
        var mail = new HomePort.Web.Mail.MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = HomePort.Web.Mail.MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        };
        await StoreAsync(HomePort.Web.Mail.MailSettings.Section, mail);
        var admin = await Factory.AddUserAsync("alerts-mail-unreadable", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == admin.Id, Ct)).Email = "unreadable-admin@example.test";
            (await db.Settings.SingleAsync(s => s.Name == HomePort.Web.Mail.MailSettings.Section, Ct)).Json = "{damaged";
            await db.SaveChangesAsync(Ct);
        });
        await UseSettingsAsync(s => s.Email = new() { Enabled = true, UserIds = [admin.Id] });

        var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(
            Factory.Services, TimeProvider.System, new SecurityAlertRetry([TimeSpan.Zero]) { Recover = TimeSpan.FromMilliseconds(50) });
        await sender.StartAsync(Ct);
        var alert = new SecurityAlert(SecurityEvent.ImportRun, $"Mail read check {Guid.NewGuid():N}", "Synthetic", Now, "mail-read-check");
        try
        {
            Assert.True(sender.TryQueue(alert));
            // Longer than every try and its retry would take if a failed read counted as one.
            await Task.Delay(300, Ct);
            Assert.Contains(sender.Pending(), a => a.Id == alert.Id);

            await StoreAsync(HomePort.Web.Mail.MailSettings.Section, mail);
            await sender.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        }
        finally
        {
            await StoreAsync(HomePort.Web.Mail.MailSettings.Section, mail);
            await sender.StopAsync(Ct);
            sender.Dispose();
        }

        var row = await ReadDbAsync(db => db.SecurityAlertDeliveries.SingleAsync(d => d.AlertId == alert.Id, Ct));
        Assert.True(row.Delivered, row.Detail);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public async Task Email_signing_in_with_a_user_name_is_ready_only_with_a_readable_password()
    {
        await StoreAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings
        {
            Host = "smtp.example.test",
            FromAddress = "homeport@example.test",
            Username = "alerts-smtp-user",
        });
        var admin = await Factory.AddUserAsync("alerts-mail-ready", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == admin.Id, Ct)).Email = "ready-admin@example.test";
            await db.SaveChangesAsync(Ct);
        });
        await UseSettingsAsync(s => s.Email = new() { Enabled = true, UserIds = [admin.Id] });

        async Task<AdminStatus> EmailStatusAsync()
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            return (await SecurityAlertStatus.LoadAsync(scope.ServiceProvider, Ct))[AlertChannel.Email].Status;
        }

        try
        {
            await ClearSecretAsync(HomePort.Web.Mail.MailSettings.PasswordSecret);
            Assert.Equal(AdminStatus.NeedsSetup, await EmailStatusAsync());

            await SetSecretAsync(HomePort.Web.Mail.MailSettings.PasswordSecret, "synthetic-smtp-password");
            Assert.NotEqual(AdminStatus.NeedsSetup, await EmailStatusAsync());
        }
        finally
        {
            await ClearSecretAsync(HomePort.Web.Mail.MailSettings.PasswordSecret);
            await StoreAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings());
        }
    }

    [Fact]
    public async Task An_email_test_part_way_through_its_admins_does_not_hide_the_last_problem()
    {
        var first = await Factory.AddUserAsync("alerts-test-first", GroupLevels.Admin);
        var second = await Factory.AddUserAsync("alerts-test-second", GroupLevels.Admin);
        await Factory.UpdateAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == first.Id, Ct)).Email = "test-first@example.test";
            (await db.Users.SingleAsync(u => u.Id == second.Id, Ct)).Email = "test-second@example.test";
            await db.SaveChangesAsync(Ct);
        });
        await UseSettingsAsync(s => s.Email = new() { Enabled = true, UserIds = [first.Id, second.Id] });

        // The newest email alert so far failed.
        _fixture.Clock.Advance(TimeSpan.FromHours(1));
        await Factory.UpdateAsync(db =>
        {
            db.SecurityAlertDeliveries.Add(new()
            {
                Time = Now, Event = "import", Title = "Failed earlier", Channel = "email", Delivered = false, AlertId = Guid.NewGuid(), Target = $"email:{first.Id}",
            });
            return db.SaveChangesAsync(Ct);
        });
        _fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        var sender = await SignedInAdminAsync("alerts-test-sender", GroupLevels.Admin);

        // Looked at while the test is with the second admin: the first one's row is in, the second's isn't yet.
        AdminStatus? during = null;
        await using var smtp = new SelfService.FakeSmtpServer
        {
            RefuseRecipient = to =>
            {
                if (to == "test-second@example.test")
                {
                    using var scope = Factory.Services.CreateScope();
                    during = SecurityAlertStatus.LoadAsync(scope.ServiceProvider, Ct).GetAwaiter().GetResult()[AlertChannel.Email].Status;
                }

                return false;
            },
        };
        await StoreAsync(HomePort.Web.Mail.MailSettings.Section, new HomePort.Web.Mail.MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = HomePort.Web.Mail.MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        });

        var (sent, message) = await SecurityAlertsAdmin.SendTestAsync(Scopes, sender, AlertChannel.Email, Ct);

        Assert.True(sent, message);
        Assert.Equal(AdminStatus.Problem, during);
        await using var after = Factory.Services.CreateAsyncScope();
        Assert.Equal(AdminStatus.Ok, (await SecurityAlertStatus.LoadAsync(after.ServiceProvider, Ct))[AlertChannel.Email].Status);
    }

    [Fact]
    public async Task The_channel_status_reads_whole_alerts_however_many_rows_came_before()
    {
        // A channel of its own, so the other tests' deliveries don't count.
        const string channel = "email-status-whole";
        var failed = Guid.NewGuid();
        var pending = Guid.NewGuid();
        await Factory.UpdateAsync(db =>
        {
            SecurityAlertDelivery Row(Guid id, int second, bool delivered, int target) => new()
            {
                Time = Now.AddSeconds(second), Event = "test", Title = "Test alert", Channel = channel, Delivered = delivered, AlertId = id, Target = $"email:{target}",
            };

            // An alert whose one failure came first, then 600 admins it reached; then a newer one still being sent.
            db.SecurityAlertDeliveries.Add(Row(failed, 0, false, 0));
            db.SecurityAlertDeliveries.AddRange(Enumerable.Range(1, 600).Select(i => Row(failed, 1, true, i)));
            db.SecurityAlertDeliveries.AddRange(Enumerable.Range(1, 600).Select(i => Row(pending, 2, true, i)));
            return db.SaveChangesAsync(Ct);
        });

        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        Assert.False(await SecurityAlertStatus.LastDeliveredAsync(db, channel, new HashSet<Guid> { pending }, Ct));
        Assert.True(await SecurityAlertStatus.LastDeliveredAsync(db, channel, new HashSet<Guid>(), Ct));
    }

    [Fact]
    public async Task A_Logbook_source_that_disconnected_itself_is_always_alerted()
    {
        // Its app's alerts are off, and it isn't one of them.
        await UseSettingsAsync(s => s.AlertsFromRigging = false);
        await ScanAsync();
        var install = Guid.NewGuid().ToString("N");
        for (var i = 1; i <= 2; i++)
        {
            await AuditAsync(HomePort.Web.Logbook.LogbookSources.DisconnectedAction, $"Logbook source {i} 'rigging://{install}'", null);
        }

        var alerts = (await ScanAsync()).Where(a => a.Title == "Rigging disconnected itself").ToList();

        // Paired again and disconnected again is a second one, never held back as a repeat.
        Assert.Equal(2, alerts.Count);
        Assert.All(alerts, a =>
        {
            Assert.Equal((SecurityEvent.RiggingAlert, true, true), (a.Event, a.Always, a.Privileged));
            Assert.StartsWith($"Rigging ({install[..8]}) ended its own connection", a.Text, StringComparison.Ordinal);
        });
    }

    private Task<IReadOnlyList<SecurityAlert>> ScanAsync() => Watcher.ScanAsync(Ct);

    // Delivers one alert with a sender of its own, so no other test's deliveries share its workers, and waits until every
    // channel is done with it.
    private async Task DeliverWithOwnSenderAsync(SecurityAlert alert)
    {
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(Factory.Services);
        await sender.StartAsync(Ct);
        await sender.DeliverAsync(alert, Ct);
        await sender.StopAsync(Ct);
    }

    private async Task UseSettingsAsync(Action<SecurityAlertSettings>? change = null)
    {
        var settings = new SecurityAlertSettings();
        change?.Invoke(settings);
        await StoreAsync(SecurityAlertSettings.Section, settings);
    }

    private async Task<SecurityAlertSettings> ReadSettingsAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, Ct);
    }

    private async Task StoreAsync<T>(string section, T value)
        where T : class
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, value, Ct);
    }

    private async Task SetSecretAsync(string name, string value)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(name, value, Ct);
    }

    private async Task<string?> GetSecretAsync(string name)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(name, Ct);
    }

    private async Task ClearSecretAsync(string name)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().RemoveAsync(name, Ct);
    }

    private Task AuditAsync(string action, string? detail, User? user, string? sessionId = null) =>
        Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = Now, UserId = user?.Id, Username = user?.Username, Action = action, Detail = detail, SessionId = sessionId });
            await db.SaveChangesAsync(Ct);
        });

    private Task SetGroupAsync(User user, int groupId, string actor) =>
        Factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == user.Id, Ct);
            var before = row.GroupId;
            row.GroupId = groupId;
            db.AuditLog.Add(new AuditEntry
            {
                Time = Now,
                Username = actor,
                Action = "user.update",
                Detail = $"User {user.Id} '{user.Username}': group {before} to {groupId}",
            });
            await db.SaveChangesAsync(Ct);
        });

    private async Task<string> AddSessionAsync(User user, string userAgent, string ip, DateTime created)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session
            {
                Id = id,
                UserId = user.Id,
                Created = created,
                LastSeen = created,
                Expires = created.AddDays(30),
                IpAddress = ip,
                UserAgent = userAgent,
                Method = PasswordSignIn.LocalMethod,
            });
            await db.SaveChangesAsync(Ct);
        });
        return id;
    }

    // What a password sign-in leaves behind: its session and a signin.ok entry naming it.
    private async Task SignInAsync(User user, string userAgent, string ip) =>
        await AuditAsync("signin.ok", $"method=local ip={ip}", user, await AddSessionAsync(user, userAgent, ip, Now));

    private static async Task WaitUntilAsync(Func<Task<bool>> done)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(TimeSpan.FromMinutes(2));
        while (!await done())
        {
            await Task.Delay(20, guard.Token);
        }
    }

    private async Task<List<AuditEntry>> EntriesAsync(string action)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking().Where(a => a.Action == action).ToListAsync(Ct);
    }

    private async Task<T> ReadDbAsync<T>(Func<HomePortDb, Task<T>> read)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }

    // Reads captured requests until one matches; requests from earlier tests that don't match are skipped.
    private async Task<SecurityAlertsFixture.Captured> NextRequestAsync(Func<SecurityAlertsFixture.Captured, bool> match)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(TimeSpan.FromMinutes(2));
        while (true)
        {
            var request = await _fixture.Requests.Reader.ReadAsync(guard.Token);
            if (match(request))
            {
                return request;
            }
        }
    }

    private async Task<CurrentUser> SignedInAdminAsync(string name, int groupId)
    {
        var user = await Factory.AddUserAsync(name, groupId);
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        await Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = sessionId, UserId = user.Id, Created = Now, LastSeen = Now, Expires = Now.AddHours(1) });
            await db.SaveChangesAsync(Ct);
        });
        return new CurrentUser(user.Id, user.Username, groupId, sessionId);
    }

    // Every channel secret left as stored, as the page sends them back untouched.
    private static readonly SecurityAlertSecrets Kept = new(SecretStore.Masked, SecretStore.Masked, SecretStore.Masked, SecretStore.Masked);

    private Task<HomePort.Web.Admin.AdminError?> SaveAsync(CurrentUser caller, Action<SecurityAlertSettings> change, SecurityAlertSecrets typed)
    {
        var settings = new SecurityAlertSettings();
        change(settings);
        return HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(Scopes, caller, _fixture.Clock,
            (services, current) => SecurityAlertsAdmin.SaveAsync(Confirmed.Call(services, current), settings, typed));
    }

    // The webhook on, with its address and signing secret stored.
    private async Task UseWebhookAsync(Action<SecurityAlertSettings>? change = null)
    {
        await UseSettingsAsync(s =>
        {
            s.Webhook = new() { Enabled = true, Host = "hooks.example.test" };
            change?.Invoke(s);
        });
        await SetSecretAsync(SecurityAlertSettings.WebhookUrlName, WebhookUrl);
        await SetSecretAsync(SecurityAlertSettings.WebhookSecretName, WebhookSecret);
    }
}
