using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.SecurityAlerts;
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
            },
        };

    internal ManualTimers Clock { get; } = new() { StoppedAt = DateTimeOffset.UtcNow };

    public HomePortFactory Factory { get; }

    public Channel<Captured> Requests { get; } = Channel.CreateUnbounded<Captured>();

    public Func<HttpRequestMessage, HttpStatusCode> Respond { get; set; } = _ => HttpStatusCode.OK;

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
        Assert.Equal("3 failed sign-ins for alerts-guessed", account.Title);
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
        await ScanAsync();

        await AuditAsync("user.2fa.off", null, admin);
        await AuditAsync("user.2fa.off", null, member);
        await AuditAsync("user.2fa.reset", $"two-factor sign-in turned off for user {admin.Id}", member);
        await AuditAsync("gate.proxy", "Built-in gate on, 1 LAN network(s)", admin);
        await AuditAsync("gate.proxy", "Built-in gate off, 1 LAN network(s)", admin);
        await AuditAsync("gate.proxy", "Built-in gate off, 2 LAN network(s)", admin);
        await AuditAsync(AuditAlerts.ApiKeyAction, "New API key generated", admin);
        await StoreAsync(LdapSettings.Section, new LdapSettings { Hosts = ["ldaps://dc.example.test"], VerifyCertificate = false });

        var raised = await ScanAsync();

        Assert.All(raised, a => Assert.Equal(SecurityEvent.ProtectionOff, a.Event));
        Assert.Equal(
            ["Two-factor sign-in turned off for admin alerts-2fa-admin", "Built-in gate switched off", "API key replaced", "Directory (LDAP): TLS check weakened"],
            raised.Select(a => a.Title));
        Assert.Contains("They turned it off themselves", raised[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_import_alerts_and_a_switched_off_event_stays_quiet()
    {
        await UseSettingsAsync(s => s.NewAdmin = false);
        await ScanAsync();

        await Factory.AddUserAsync("alerts-quiet-admin", GroupLevels.Admin);
        await AuditAsync("import.organizr", "3 users, 4 tabs", null);

        var alert = Assert.Single(await ScanAsync());
        Assert.Equal(SecurityEvent.ImportRun, alert.Event);
        Assert.StartsWith("The import command imported", alert.Text, StringComparison.Ordinal);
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
            s.Webhook = new() { Enabled = true, Url = WebhookUrl };
            s.Ntfy = new() { Enabled = true, Server = "https://ntfy.example.test", Topic = "homeport-alerts" };
        });
        await SetSecretAsync(SecurityAlertSettings.WebhookSecretName, WebhookSecret);
        await SetSecretAsync(SecurityAlertSettings.NtfyTokenName, NtfyToken);
        // A name that reads like a secret is masked, like everything else that could be one.
        var user = await Factory.AddUserAsync("alerts-password=Hunter2synthetic", GroupLevels.User);
        await ScanAsync();

        await AuditAsync("signin.failed", "ip=203.0.113.21", user);
        await AuditAsync("signin.failed", "ip=203.0.113.21", user);
        var alert = Assert.Single(await ScanAsync());

        var webhook = await NextRequestAsync(r => r.Uri.Host == "hooks.example.test" && r.Text.Contains(alert.Id.ToString(), StringComparison.Ordinal));
        var ntfy = await NextRequestAsync(r => r.Uri.Host == "ntfy.example.test" && r.Text.Contains("homeport-alerts", StringComparison.Ordinal));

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
    public async Task A_failing_webhook_is_retried_then_audited_without_the_payload()
    {
        await UseSettingsAsync(s => s.Webhook = new() { Enabled = true, Url = WebhookUrl });
        await SetSecretAsync(SecurityAlertSettings.WebhookSecretName, WebhookSecret);
        var sender = Factory.Services.GetRequiredService<SecurityAlertSender>();
        var alert = new SecurityAlert(SecurityEvent.ImportRun, "Retry check alert", "Synthetic text for the retry check", Now, "retry-check");
        _fixture.Respond = _ => HttpStatusCode.ServiceUnavailable;
        try
        {
            await sender.DeliverAsync(alert, Ct);
        }
        finally
        {
            _fixture.Respond = _ => HttpStatusCode.OK;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await NextRequestAsync(r => r.Text.Contains(alert.Id.ToString(), StringComparison.Ordinal));
        }

        var delivery = await ReadDbAsync(db => db.SecurityAlertDeliveries.SingleAsync(d => d.Title == alert.Title, Ct));
        Assert.False(delivery.Delivered);
        Assert.Equal(3, delivery.Attempts);
        var failure = Assert.Single(await EntriesAsync(SecurityAlertSender.FailedAction), e => e.Detail!.Contains("import alert", StringComparison.Ordinal));
        Assert.Equal("Webhook, import alert: HTTP 503 after 3 attempt(s)", failure.Detail);
        Assert.DoesNotContain("Synthetic text", failure.Detail, StringComparison.Ordinal);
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
        var error = await SaveAsync(admin, s => s.Webhook = new() { Enabled = true, Url = "https://10.0.0.7/hook" }, WebhookSecret);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, error!.Status);
        Assert.Null(await SaveAsync(admin, s => s.Webhook = new() { Enabled = true, Url = "https://10.0.0.7/hook", AllowLan = true }, WebhookSecret));
    }

    [Fact]
    public async Task Only_admins_open_the_page_change_the_settings_or_send_tests()
    {
        await UseSettingsAsync();
        var coAdmin = await SignedInAdminAsync("alerts-coadmin", GroupLevels.CoAdmin);
        var admin = await SignedInAdminAsync("alerts-admin", GroupLevels.Admin);

        var refused = await SaveAsync(coAdmin, s => s.NewAdmin = false, null);
        Assert.Equal(StatusCodes.Status403Forbidden, refused!.Status);
        Assert.Equal((false, SecurityAlertsAdmin.AdminOnly), await SecurityAlertsAdmin.SendTestAsync(Scopes, coAdmin, AlertChannel.Webhook, Ct));
        Assert.True((await ReadSettingsAsync()).NewAdmin);
        using (var client = await Factory.SignedInClientAsync(await Factory.AddUserAsync("alerts-page-coadmin", GroupLevels.CoAdmin)))
        using (var page = await client.GetAsync(new Uri("/admin/security-alerts", UriKind.Relative), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);
        }

        // An admin saves (the secret write-only), and the webhook's test goes out at once and is listed and audited.
        Assert.Equal(SecurityAlertsAdmin.NeedsSecret, (await SaveAsync(admin, s => s.Webhook = new() { Enabled = true, Url = WebhookUrl }, string.Empty))!.Message);
        Assert.Null(await SaveAsync(admin, s => s.Webhook = new() { Enabled = true, Url = WebhookUrl }, WebhookSecret));
        Assert.Null(await SaveAsync(admin, s => s.Webhook = new() { Enabled = true, Url = WebhookUrl }, SecretStore.Masked));
        var (sent, message) = await SecurityAlertsAdmin.SendTestAsync(Scopes, admin, AlertChannel.Webhook, Ct);
        Assert.True(sent, message);
        var test = await NextRequestAsync(r => r.Text.Contains("\"event\":\"test\"", StringComparison.Ordinal));
        Assert.Equal("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(WebhookSecret), test.Body)), test.Headers[SecurityAlertPayload.SignatureHeader]);
        Assert.Contains(await EntriesAsync("alerts.test"), e => e.UserId == admin.Id && e.Detail == "Webhook: HTTP 200");
        Assert.Contains(await EntriesAsync("alerts.settings"), e => e.UserId == admin.Id && !e.Detail!.Contains(WebhookSecret, StringComparison.Ordinal));
    }

    private IServiceScopeFactory Scopes => Factory.Services.GetRequiredService<IServiceScopeFactory>();

    private Task<IReadOnlyList<SecurityAlert>> ScanAsync() => Watcher.ScanAsync(Ct);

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

    private Task AuditAsync(string action, string? detail, User? user) =>
        Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = Now, UserId = user?.Id, Username = user?.Username, Action = action, Detail = detail });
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

    private Task AddSessionAsync(User user, string userAgent, string ip, DateTime created) =>
        Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session
            {
                Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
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

    // What a password sign-in leaves behind: its session and a signin.ok entry.
    private async Task SignInAsync(User user, string userAgent, string ip)
    {
        await AddSessionAsync(user, userAgent, ip, Now);
        await AuditAsync("signin.ok", $"method=local ip={ip}", user);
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

    private Task<HomePort.Web.Admin.AdminError?> SaveAsync(CurrentUser caller, Action<SecurityAlertSettings> change, string? webhookSecret)
    {
        var settings = new SecurityAlertSettings();
        change(settings);
        return HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(Scopes, caller, _fixture.Clock,
            (services, current) => SecurityAlertsAdmin.SaveAsync(services, current, settings, webhookSecret, null));
    }
}
