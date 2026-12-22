using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.UptimeKuma;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.UptimeKuma;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Monitors;

public sealed class UptimeKumaWidgetTests : IDisposable
{
    private const string ApiKey = "uk1_synthetic-api-key";
    private const string CompatPath = "/api/v2/homepage/kuma/data";
    private const string Type = UptimeKumaWidget.TypeId;

    // Uptime Kuma's metrics as its wiki describes them, for made-up monitors, with the process metrics around them.
    private const string Metrics = """
        # HELP process_cpu_user_seconds_total Total user CPU time spent in seconds.
        # TYPE process_cpu_user_seconds_total counter
        process_cpu_user_seconds_total 12.5
        # HELP monitor_status Monitor Status (1 = UP, 0= DOWN, 2= PENDING, 3= MAINTENANCE)
        # TYPE monitor_status gauge
        monitor_status{monitor_name="Router",monitor_type="ping",monitor_url="https://",monitor_hostname="192.0.2.1",monitor_port="null"} 1
        monitor_status{monitor_name="NAS \"main\"",monitor_type="http",monitor_url="https://admin:synthetic-url-password@nas.example.test/",monitor_hostname="null",monitor_port="null"} 0
        monitor_status{monitor_name="Backups",monitor_type="push",monitor_url="https://",monitor_hostname="null",monitor_port="null"} 2
        monitor_status{monitor_name="Mail",monitor_type="port",monitor_url="https://",monitor_hostname="mail.example.test",monitor_port="25"} 3
        # HELP monitor_response_time Monitor Response Time (ms)
        # TYPE monitor_response_time gauge
        monitor_response_time{monitor_name="Router",monitor_type="ping",monitor_url="https://",monitor_hostname="192.0.2.1",monitor_port="null"} 12
        monitor_response_time{monitor_name="NAS \"main\"",monitor_type="http",monitor_url="https://admin:synthetic-url-password@nas.example.test/",monitor_hostname="null",monitor_port="null"} 1534
        monitor_response_time{monitor_name="Backups",monitor_type="push",monitor_url="https://",monitor_hostname="null",monitor_port="null"} -1
        """;

    private readonly MonitorTestApp _app = new(UptimeKumaFeed.ClientName, TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public UptimeKumaWidgetTests()
    {
        _app.Upstream.Respond = request =>
            request.RequestUri!.AbsolutePath == "/kuma/metrics" && request.Headers.Authorization?.ToString() == Basic(ApiKey)
                ? FakeUpstream.Text(Metrics)
                : FakeUpstream.Status(HttpStatusCode.Unauthorized);
        // A busy machine can't make a fake's instant answer time out (the request timeout above is far away) or a cached
        // reading run out between a test's requests (its clock stands still).
        _app.Configure = services => services.AddSingleton(new UpstreamCache<UptimeKumaReading>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }));
    }

    public void Dispose() => _app.Dispose();

    private static string Basic(string key) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + key));

    private static UptimeKumaSettings Settings(Action<UptimeKumaSettings>? change = null)
    {
        var settings = new UptimeKumaSettings { Url = "http://kuma.test:3001/kuma" };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(UptimeKumaSettings? settings = null, string? apiKey = ApiKey, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(UptimeKumaSettings.Section, settings ?? Settings());
        if (apiKey is not null)
        {
            await _app.SetSecretAsync(UptimeKumaSettings.ApiKeySecret, apiKey);
        }
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_uptime_kuma()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageUptimeKumaEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await MonitorTestApp.CardAsync(guest, Type)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "uptimeKumaURL was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_lists_monitors_worst_first_with_latency_and_no_urls_or_key()
    {
        await SetUpAsync(Settings(s => s.Header = "Status"));
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Status", data.GetProperty("title").GetString());
        Assert.Equal("1 up · 1 down · 2 other", data.GetProperty("summary").GetString());
        var monitors = data.GetProperty("monitors").EnumerateArray().ToList();
        Assert.Equal(["NAS \"main\"", "Backups", "Mail", "Router"], monitors.Select(m => m.GetProperty("name").GetString()));
        Assert.Equal(["Down", "Pending", "Maintenance", "Up"], monitors.Select(m => m.GetProperty("status").GetString()));
        Assert.Equal("1.5 s", monitors[0].GetProperty("latency").GetString());
        Assert.Equal(JsonValueKind.Null, monitors[1].GetProperty("latency").ValueKind);
        Assert.Equal("12 ms", monitors[3].GetProperty("latency").GetString());
        Assert.True(monitors[0].GetProperty("down").GetBoolean());
        Assert.Equal(Basic(ApiKey), Assert.Single(_app.Upstream.Requests).Headers.Authorization?.ToString());
        AssertNoSecrets(body);
    }

    [Fact]
    public async Task The_compat_route_returns_monitors_and_options_and_shares_one_fetch()
    {
        await SetUpAsync(Settings(s => s.ShowLatency = false));
        using var user = await _app.UserAsync();

        using var response = await user.GetAsync(new Uri(CompatPath, UriKind.Relative), Cancel);
        var result = await CompatCalls.GetAsync(user, CompatPath);
        await MonitorTestApp.CardAsync(user, Type);

        var cacheControl = response.Headers.CacheControl;
        Assert.True(cacheControl is { Private: true, NoCache: true }, cacheControl?.ToString());
        result.AssertSuccess(null);
        var monitors = result.Data.GetProperty("monitors").EnumerateArray().ToList();
        Assert.Equal(4, monitors.Count);
        Assert.Equal(("Router", "ping", 1, 12.0), (monitors[0].GetProperty("name").GetString(), monitors[0].GetProperty("type").GetString(),
            monitors[0].GetProperty("status").GetInt32(), monitors[0].GetProperty("latency").GetDouble()));
        Assert.False(result.Data.GetProperty("options").GetProperty("showLatency").GetBoolean());
        // Three requests, one call to Uptime Kuma: the reading is shared for a few seconds.
        Assert.Single(_app.Upstream.Requests);
        AssertNoSecrets(result.Data.GetRawText());
    }

    [Fact]
    public async Task A_refused_key_shows_a_line_on_the_card_and_409_in_compat()
    {
        await SetUpAsync(apiKey: "uk1_wrong-synthetic-key");
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Uptime Kuma didn't accept the API key.", JsonElement.Parse(body).GetProperty("problem").GetString());
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        compat.AssertError(HttpStatusCode.Conflict, UptimeKumaCompat.ConnectionError);
    }

    [Fact]
    public async Task An_unreachable_app_gives_502_and_500_without_leaking_the_error()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        compat.AssertError(HttpStatusCode.InternalServerError, UptimeKumaCompat.ConnectionError);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        _app.AssertNotLogged(ApiKey);
    }

    [Fact]
    public async Task A_stalled_body_times_out_instead_of_holding_the_request()
    {
        _app.RequestTimeout = TimeSpan.FromSeconds(1);
        _app.Upstream.StallBody = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        // The body never ends, so answering at all means HomePort gave up reading it.
        var (status, _) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.True(_app.Upstream.StalledReadsCancelled > 0);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, UptimeKumaCompat.ConnectionError);
    }

    [Theory]
    [InlineData("<html><body>Sign in</body></html>")]
    [InlineData("\u0000\u0001 garbage {{{")]
    public async Task A_page_that_isnt_metrics_is_an_unreadable_answer(string page)
    {
        _app.Upstream.Respond = _ => FakeUpstream.Text(page, "text/html");
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, UptimeKumaCompat.ConnectionError);
    }

    [Fact]
    public async Task The_compat_route_refuses_cross_site_browser_requests()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(CompatPath, UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        (await CompatCalls.SendAsync(user, request)).AssertError(HttpStatusCode.Unauthorized, $"Not authorized for current Route: {CompatPath}");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public void The_parser_reads_the_text_format_and_skips_what_it_cant()
    {
        var text = string.Join('\n',
            "# a comment",
            "up 1",
            "with_ts{a=\"x\"} 2.5 1700000000000",
            "escaped{a=\"q\\\"uote\\\\ and\\nline\",b=\"2\",} NaN",
            "spaced { a = \"1\" } +Inf",
            "broken{a=\"unterminated} 1",
            "nolabelvalue{a=} 1",
            "novalue{a=\"1\"}",
            "9starts_with_digit 1",
            "toolong{a=\"" + new string('x', PrometheusText.MaxLabelValueLength + 10) + "\"} 1",
            "\r");

        var samples = PrometheusText.Parse(text, new HashSet<string> { "with_ts", "escaped", "spaced", "toolong" }, 10, out var valid);

        Assert.Equal(4, valid);
        Assert.Equal(["with_ts", "escaped", "spaced"], samples.Select(s => s.Name));
        Assert.Equal(2.5, samples[0].Value);
        Assert.Equal("q\"uote\\ and\nline", samples[1].Labels["a"]);
        Assert.True(double.IsNaN(samples[1].Value));
        Assert.True(double.IsPositiveInfinity(samples[2].Value));
        Assert.Equal("1", samples[2].Labels["a"]);
    }

    [Fact]
    public void Monitors_are_bounded_and_told_apart_by_id_when_there_is_one()
    {
        var lines = Enumerable.Range(0, UptimeKumaClient.MaxMonitors + 50)
            .Select(i => $"monitor_status{{monitor_id=\"{i}\",monitor_name=\"same\"}} 1");

        var monitors = UptimeKumaClient.Monitors(string.Join('\n', lines))!;

        Assert.Equal(UptimeKumaClient.MaxMonitors, monitors.Count);
        Assert.Null(UptimeKumaClient.Monitors("just some text"));
        Assert.Empty(UptimeKumaClient.Monitors("process_cpu_seconds_total 1")!);
    }

    [Fact]
    public async Task Saving_keeps_the_key_only_for_the_same_connection_and_co_admins_keep_the_admins_connection()
    {
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var time = services.GetRequiredService<TimeProvider>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Assert.Equal(UptimeKumaAdmin.ReenterApiKey,
            (await UptimeKumaAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel))?.Message);
        Assert.Equal(UptimeKumaAdmin.ReenterApiKey,
            (await UptimeKumaAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.DisableCertCheck = true), null, Cancel))?.Message);
        Assert.Equal(UptimeKumaAdmin.ReenterApiKey,
            (await UptimeKumaAdmin.TestAsync(services, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel)).Message);
        Assert.Empty(_app.Upstream.Requests);

        // A co-admin's URL, key and certificate choices are ignored; the look of the card is theirs.
        Assert.Null(await UptimeKumaAdmin.SaveAsync(db, store, secrets, time, coAdmin,
            Settings(s => { s.Url = "http://evil.test"; s.DisableCertCheck = true; s.Header = "Uptime"; }), "uk1_co-admin-key", Cancel));
        var saved = await store.GetAsync<UptimeKumaSettings>(UptimeKumaSettings.Section, Cancel);
        Assert.Equal(("http://kuma.test:3001/kuma", false, "Uptime"), (saved.Url, saved.DisableCertCheck, saved.Header));
        Assert.Equal(ApiKey, await secrets.GetAsync(UptimeKumaSettings.ApiKeySecret, Cancel));

        Assert.NotNull(await UptimeKumaAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.RefreshMs = 1000), SecretStore.Masked, Cancel));
        Assert.NotNull(await UptimeKumaAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.Url = "ftp://kuma.test"), "uk1_new", Cancel));
        Assert.Null(await UptimeKumaAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.Url = "http://elsewhere.test"), "uk1_new-synthetic", Cancel));
        Assert.Equal("uk1_new-synthetic", await secrets.GetAsync(UptimeKumaSettings.ApiKeySecret, Cancel));
        Assert.Equal(2, (await _app.Factory.AuditAsync("homepage.update")).Count);
    }

    [Fact]
    public async Task The_admin_test_uses_the_stored_key_and_says_what_went_wrong()
    {
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);

        var ok = await UptimeKumaAdmin.TestAsync(scope.ServiceProvider, admin, Settings(), SecretStore.Masked, Cancel);
        var refused = await UptimeKumaAdmin.TestAsync(scope.ServiceProvider, admin, Settings(), "uk1_wrong", Cancel);
        _app.Upstream.Down = true;
        var down = await UptimeKumaAdmin.TestAsync(scope.ServiceProvider, admin, Settings(), SecretStore.Masked, Cancel);

        Assert.Equal((true, "Connected. Uptime Kuma reports 4 monitor(s)."), ok);
        Assert.Equal((false, "Uptime Kuma didn't accept the API key."), refused);
        Assert.Equal((false, "Uptime Kuma couldn't be reached. Check the URL and the certificate options."), down);
        _app.AssertNotLogged(ApiKey);
    }

    [Fact]
    public void Monitors_without_an_id_are_told_apart_by_their_full_labels()
    {
        var shared = "https://example.test/" + new string('a', 300);
        var text = string.Join('\n',
            $"monitor_status{{monitor_name=\"Web\",monitor_type=\"http\",monitor_url=\"{shared}/one\"}} 1",
            $"monitor_status{{monitor_name=\"Web\",monitor_type=\"http\",monitor_url=\"{shared}/two\"}} 0",
            // A separator inside a value can't make two different label sets look the same.
            "monitor_status{monitor_name=\"A\\nB\",monitor_type=\"\"} 1",
            "monitor_status{monitor_name=\"A\",monitor_type=\"B\\n\"} 0");

        var monitors = UptimeKumaClient.Monitors(text)!;

        Assert.Equal([1, 0, 1, 0], monitors.Select(m => m.Status ?? -1));
    }

    [Fact]
    public async Task Compact_tiles_tell_statuses_apart_by_symbol_and_title_not_only_colour()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        await _app.Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });

        var monitors = JsonElement.Parse((await MonitorTestApp.CardAsync(user, Type)).Body).GetProperty("monitors").EnumerateArray().ToList();
        var page = await user.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);

        Assert.Equal(4, monitors.Select(m => m.GetProperty("symbol").GetString()).Distinct().Count());
        Assert.Equal("NAS \"main\": Down", monitors[0].GetProperty("label").GetString());
        Assert.Contains("data-hp-text=\"symbol\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-attr=\"title:label\"", page, StringComparison.Ordinal);
    }

    private static void AssertNoSecrets(string text)
    {
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-url-password", text, StringComparison.Ordinal);
        Assert.DoesNotContain("nas.example.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("192.0.2.1", text, StringComparison.Ordinal);
    }
}
