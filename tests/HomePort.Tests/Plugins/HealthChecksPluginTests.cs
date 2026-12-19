using System.Net;
using HomePort.Data;
using HomePort.Web.Plugins;
using HomePort.Web.Plugins.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests.Plugins;

/// <summary>The HealthChecks plugin: pings per service, who may run it, the outbound address rules and the item list.</summary>
public sealed class HealthChecksPluginTests : IClassFixture<StubPluginNetwork>
{
    private const string RunPath = "/api/v2/plugins/healthchecks/run";

    private readonly StubPluginNetwork _network;

    public HealthChecksPluginTests(StubPluginNetwork network) => _network = network;

    private HomePortFactory Factory => _network.Factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_run_sends_a_success_or_failure_ping_for_each_enabled_service()
    {
        await UseAsync(new HealthChecksPluginSettings
        {
            Enabled = true,
            PingUrl = "https://ping.example.test/",
            UnauthorizedIsUp = true,
            Items = """
                [{"name":"Up","uuid":"uuid-up","internalURL":"http://up.example.test/","externalURL":"https://up.example.org/","enabled":true},
                 {"name":"Down","uuid":"uuid-down","internalURL":"http://down.example.test/","enabled":true},
                 {"name":"Sign-in","uuid":"uuid-auth","internalURL":"http://auth.example.test/","enabled":"true"},
                 {"name":"Off","uuid":"uuid-off","internalURL":"http://off.example.test/","enabled":false}]
                """,
        });
        _network.Respond = request => new HttpResponseMessage(request.RequestUri!.Host switch
        {
            "down.example.test" => HttpStatusCode.ServiceUnavailable,
            "auth.example.test" => HttpStatusCode.Unauthorized,
            _ => HttpStatusCode.OK,
        });
        _network.Requests.Clear();
        using var admin = await SignInAsync(GroupLevels.Admin);

        var run = await CompatCalls.GetAsync(admin, RunPath);

        run.AssertSuccess("HealthChecks ran");
        var requests = _network.Requests.Select(uri => uri.AbsoluteUri).ToList();
        Assert.Contains("https://ping.example.test/uuid-up", requests);
        Assert.Contains("https://ping.example.test/uuid-down/fail", requests);
        Assert.Contains("https://ping.example.test/uuid-auth", requests);
        Assert.Contains("https://up.example.org/", requests);
        Assert.DoesNotContain(requests, uri => uri.Contains("off.example.test", StringComparison.Ordinal) || uri.Contains("uuid-off", StringComparison.Ordinal));
        var results = run.Data.EnumerateArray().ToDictionary(r => r.GetProperty("name").GetString()!, r => (r.GetProperty("up").GetBoolean(), r.GetProperty("detail").GetString()));
        Assert.Equal((false, "HTTP 503"), results["Down"]);
        Assert.Equal((true, "HTTP 401"), results["Sign-in"]);
        Assert.All(run.Data.EnumerateArray(), r => Assert.False(r.TryGetProperty("uuid", out _)));
        Assert.Equal(3, await Factory.QueryAsync(db => db.HealthCheckResults.CountAsync(r => r.Uuid.StartsWith("uuid-"), Cancel)));
        Assert.NotEmpty(await Factory.AuditAsync("healthchecks.run"));
    }

    [Fact]
    public async Task Runs_need_the_plugin_the_group_and_homeports_own_pages()
    {
        await UseAsync(new HealthChecksPluginSettings { Enabled = true, RunGroupId = GroupLevels.PowerUser });
        using var user = await SignInAsync(GroupLevels.User);
        using var powerUser = await SignInAsync(GroupLevels.PowerUser);
        using var guest = Factory.AnonymousClient();

        var denied = await CompatCalls.GetAsync(user, RunPath);
        var anonymous = await CompatCalls.GetAsync(guest, RunPath);
        var allowed = await CompatCalls.GetAsync(powerUser, RunPath);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(RunPath, UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var crossSite = await CompatCalls.SendAsync(powerUser, request);
        await UseAsync(new HealthChecksPluginSettings());
        var off = await CompatCalls.GetAsync(powerUser, RunPath);

        denied.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        anonymous.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        allowed.AssertSuccess("HealthChecks ran");
        crossSite.AssertError(HttpStatusCode.Unauthorized, $"Not authorized for current Route: {RunPath}");
        off.AssertSuccess(null);
    }

    [Fact]
    public async Task Loopback_link_local_and_metadata_addresses_are_never_contacted()
    {
        await UseAsync(new HealthChecksPluginSettings
        {
            Enabled = true,
            PingUrl = "http://127.0.0.1:9/",
            Items = """
                [{"name":"Loopback","uuid":"ssrf-1","internalURL":"http://127.0.0.1:9/admin"},
                 {"name":"Metadata","uuid":"ssrf-2","internalURL":"http://169.254.169.254/latest/meta-data/"},
                 {"name":"IPv6 loopback","uuid":"ssrf-3","internalURL":"http://[::1]:9/"},
                 {"name":"Mapped","uuid":"ssrf-4","internalURL":"http://[::ffff:127.0.0.1]:9/"}]
                """,
        });

        // The real outbound handler, not the stub.
        await using var scope = Factory.Services.CreateAsyncScope();
        using var http = new HttpClient(PluginNetwork.Default.CreateHandler());
        var runner = new HealthChecksRunner(new PluginHttp(http), scope.ServiceProvider.GetRequiredService<HomePortDb>(), new PluginRuns(),
            TimeProvider.System, NullLogger<HealthChecksRunner>.Instance);
        var run = await runner.RunAsync(Cancel);

        Assert.True(run.Ran);
        Assert.Equal(4, run.Results.Count);
        Assert.All(run.Results, result =>
        {
            Assert.False(result.Up);
            Assert.Equal("Address not allowed (loopback, link-local or cloud metadata)", result.Detail);
            Assert.False(result.Pinged);
        });
    }

    [Theory]
    [InlineData("../admin", "http://ok.example.test/", false)]
    [InlineData("a/b/c", "http://ok.example.test/", false)]
    [InlineData("key/slug-1", "http://ok.example.test/", true)]
    [InlineData("0b1c2d3e-0000-4000-8000-000000000001", "http://user:pass@ok.example.test/", false)]
    [InlineData("0b1c2d3e-0000-4000-8000-000000000001", "ftp://ok.example.test/", false)]
    [InlineData("0b1c2d3e-0000-4000-8000-000000000001", "javascript:alert(1)", false)]
    [InlineData("0b1c2d3e-0000-4000-8000-000000000001", "http://192.168.1.10:8080/", true)]
    public void Items_need_a_safe_check_id_and_plain_web_addresses(string uuid, string url, bool usable) =>
        Assert.Equal(usable, new HealthCheckItem { Name = "App", Uuid = uuid, InternalUrl = url }.Problem() is null);

    [Fact]
    public void Two_spellings_of_one_field_keep_the_first_and_fail_strict_checks()
    {
        const string Json = """
            [{"name":"Plex","uuid":"first-id","UUID":"second-id","internalURL":"http://one.example.test/","internal_url":"http://two.example.test/"}]
            """;

        var item = Assert.Single(HealthCheckItem.Parse(Json));
        var masked = HealthCheckItem.MaskIds(Json);

        Assert.Equal(("first-id", "http://one.example.test/"), (item.Uuid, item.InternalUrl));
        Assert.False(HealthCheckItem.TryParseStrict(Json, out _));
        Assert.DoesNotContain("first-id", masked, StringComparison.Ordinal);
        Assert.DoesNotContain("second-id", masked, StringComparison.Ordinal);
    }

    [Fact]
    public void Organizr_item_lists_are_read_leniently()
    {
        var items = HealthCheckItem.Parse("""
            {"0":{"Name":"Plex","UUID":"u-1","url":"http://plex.example.test","enabled":"false"},
             "1":{"name":"Seerr","uuid":"u-2","internal_url":"http://seerr.example.test","external-URL":"https://seerr.example.org"}}
            """);

        Assert.Equal(2, items.Count);
        Assert.Equal(("Plex", "u-1", "http://plex.example.test", false), (items[0].Name, items[0].Uuid, items[0].InternalUrl, items[0].Enabled));
        Assert.Equal(("https://seerr.example.org", true), (items[1].ExternalUrl, items[1].Enabled));
        Assert.Empty(HealthCheckItem.Parse("not json"));
        Assert.Equal(items.Count, HealthCheckItem.Parse(HealthCheckItem.Serialize(items)).Count);
    }

    [Fact]
    public void A_schedule_runs_when_due_and_then_waits_for_the_next_time()
    {
        var plan = new CronPlan();
        var start = new DateTimeOffset(2026, 12, 18, 12, 1, 0, TimeSpan.Zero);

        Assert.False(plan.IsDue(true, "*/5 * * * *", start, TimeZoneInfo.Utc));
        Assert.True(plan.IsDue(true, "*/5 * * * *", start.AddMinutes(4), TimeZoneInfo.Utc));
        plan.Completed(start.AddMinutes(4), TimeZoneInfo.Utc);
        Assert.False(plan.IsDue(true, "*/5 * * * *", start.AddMinutes(6), TimeZoneInfo.Utc));
        Assert.True(plan.IsDue(true, "*/5 * * * *", start.AddMinutes(9), TimeZoneInfo.Utc));
        Assert.False(plan.IsDue(false, "*/5 * * * *", start.AddMinutes(20), TimeZoneInfo.Utc));
        Assert.False(plan.IsDue(true, "not cron", start.AddMinutes(20), TimeZoneInfo.Utc));
    }

    private Task UseAsync(HealthChecksPluginSettings settings) =>
        Factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(HealthChecksPluginSettings.Section, settings, Cancel));

    private async Task<HttpClient> SignInAsync(int group) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync(CompatCalls.Unique($"hc{group}"), group));
}
