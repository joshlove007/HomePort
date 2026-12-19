using System.Net;
using HomePort.Data;
using HomePort.Web.Compat;
using HomePort.Web.Plugins;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HomePort.Tests;

/// <summary>The <c>/api/v2/test/...</c> routes of <c>TestCompatEndpoints</c> and <c>SetupTestCompatEndpoints</c> (Plex, Emby and Jellyfin are tested with their widgets).</summary>
public sealed class TestRoutesCompatTests : IDisposable
{
    private readonly FrameCheckFakeAppTests.FakeFrameApp _app = new();
    private readonly HomePortFactory _factory;

    public TestRoutesCompatTests() => _factory = new HomePortFactory
    {
        TestServices = services =>
        {
            services.AddSingleton(new FrameCheckSettings(TimeSpan.FromSeconds(5), _ => _app));
            // The heartbeat tests beat themselves; the real schedulers would beat in between.
            foreach (var hosted in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                (s.ImplementationType == typeof(PluginScheduler) || s.ImplementationType == typeof(AvatarRefreshService))).ToList())
            {
                services.Remove(hosted);
            }
        },
    };

    public void Dispose()
    {
        _factory.Dispose();
        _app.Dispose();
    }

    private async Task<HttpClient> ClientAsync(int groupId) =>
        await _factory.SignedInClientAsync(await _factory.AddUserAsync($"test-routes-{Guid.NewGuid():N}"[..24], groupId));

    [Fact]
    public async Task The_frame_check_runs_the_tab_editors_check_for_co_admins()
    {
        using var user = await ClientAsync(GroupLevels.User);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        (await CompatCalls.PostAsync(user, "/api/v2/test/iframe", new { url = "https://app.example.test/" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/iframe", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "url was not supplied");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/iframe", new { url = "ftp://app.example.test/" }))
            .AssertError(HttpStatusCode.UnprocessableEntity, "Only http:// and https:// addresses without a user name or password can be checked.");
        Assert.Empty(_app.Requests);

        var allowed = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/iframe", new { url = "http://app.example.test/" });
        allowed.AssertSuccess("app.example.test doesn't stop HomePort from showing it.");
        Assert.Equal("allowed", allowed.Data.GetProperty("verdict").GetString());

        _app.Respond = (_, _) =>
        {
            var page = new HttpResponseMessage(HttpStatusCode.OK);
            page.Headers.TryAddWithoutValidation("X-Frame-Options", "DENY");
            return Task.FromResult(page);
        };
        var blocked = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/iframe", new { url = "http://app.example.test/?token=synthetic" });
        blocked.AssertError(HttpStatusCode.Conflict, "app.example.test tells browsers never to show it inside another page (X-Frame-Options: DENY).");
        Assert.True(blocked.Data.GetProperty("suggestNewWindow").GetBoolean());

        _app.Respond = (_, _) => throw new HttpRequestException("refused");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/iframe", new { url = "http://app.example.test/" }))
            .AssertError(HttpStatusCode.InternalServerError, FrameCheck.CouldNotTell.Message);

        var audit = await _factory.AuditAsync("tab.framecheck");
        Assert.Contains(audit, a => a.Detail == "Frame check of app.example.test:80: blocked");
        Assert.DoesNotContain(audit, a => a.Detail!.Contains("synthetic", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Slack_logs_are_not_supported()
    {
        using var user = await ClientAsync(GroupLevels.User);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        (await CompatCalls.PostAsync(user, "/api/v2/test/slack-logs", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/slack-logs", new { })).AssertError(HttpStatusCode.NotImplemented, TestCompatEndpoints.SlackNotSupported);
    }

    [Fact]
    public async Task A_cron_schedule_is_checked_with_the_schedulers_own_parser()
    {
        using var user = await ClientAsync(GroupLevels.User);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        (await CompatCalls.PostAsync(user, "/api/v2/test/cron", new { schedule = "*/5 * * * *" })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/cron", new { })).AssertError(HttpStatusCode.UnprocessableEntity, "schedule was not supplied");

        var valid = await CompatCalls.PostAsync(coAdmin, "/api/v2/test/cron", new { schedule = "*/5 * * * *" });
        valid.AssertSuccess(SetupTestCompatEndpoints.CronValid);
        Assert.True(DateTimeOffset.Parse(valid.Data.GetProperty("next").GetString()!, System.Globalization.CultureInfo.InvariantCulture) > DateTimeOffset.UtcNow);
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/cron", new { cron = "30 3 * * MON-FRI" })).AssertSuccess(SetupTestCompatEndpoints.CronValid);

        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/cron", new { schedule = "61 * * * *" })).AssertError(HttpStatusCode.UnprocessableEntity, SetupTestCompatEndpoints.CronInvalid);
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/cron", new { schedule = "0 0 30 2 *" })).AssertError(HttpStatusCode.UnprocessableEntity, SetupTestCompatEndpoints.CronInvalid);
    }

    [Fact]
    public async Task The_cron_heartbeat_says_whether_every_scheduler_is_going_round()
    {
        using var user = await ClientAsync(GroupLevels.User);
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        var heartbeat = _factory.Services.GetRequiredService<SchedulerHeartbeat>();
        (await CompatCalls.GetAsync(user, "/api/v2/test/cron")).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");

        var never = await CompatCalls.GetAsync(coAdmin, "/api/v2/test/cron");
        never.AssertError(HttpStatusCode.InternalServerError, SetupTestCompatEndpoints.CronNotRunning);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, never.Data.GetProperty("plugins").GetProperty("lastRun").ValueKind);

        heartbeat.Beat(SchedulerHeartbeat.Plugins, DateTimeOffset.UtcNow);
        heartbeat.Beat(SchedulerHeartbeat.Avatars, DateTimeOffset.UtcNow);
        var running = await CompatCalls.GetAsync(coAdmin, "/api/v2/test/cron");
        running.AssertSuccess(SetupTestCompatEndpoints.CronRunning);
        Assert.True(running.Data.GetProperty("avatars").GetProperty("running").GetBoolean());

        heartbeat.Beat(SchedulerHeartbeat.Plugins, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11));
        var stalled = await CompatCalls.GetAsync(coAdmin, "/api/v2/test/cron");
        stalled.AssertError(HttpStatusCode.InternalServerError, SetupTestCompatEndpoints.CronNotRunning);
        Assert.False(stalled.Data.GetProperty("plugins").GetProperty("running").GetBoolean());
        Assert.True(stalled.Data.GetProperty("avatars").GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task The_wizard_path_check_only_looks_at_the_data_folder_and_only_before_the_first_account()
    {
        using var guest = _factory.AnonymousClient();
        var outside = Path.Combine(_factory.DataPath, "outside");
        var answer = await CompatCalls.PostAsync(guest, "/api/v2/test/path", new { path = outside });
        answer.AssertSuccess(SetupTestCompatEndpoints.FolderWritable);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, answer.Data.ValueKind);
        Assert.False(Directory.Exists(outside));

        await _factory.AddUserAsync("first-admin", GroupLevels.Admin);
        (await CompatCalls.PostAsync(guest, "/api/v2/test/path", new { path = outside })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
    }

    [Fact]
    public async Task The_folder_and_database_checks_are_for_admins_and_ignore_what_the_request_names()
    {
        using var coAdmin = await ClientAsync(GroupLevels.CoAdmin);
        using var admin = await ClientAsync(GroupLevels.Admin);
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/folder", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/database", new { })).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");

        var folder = await CompatCalls.PostAsync(admin, "/api/v2/test/folder", new { path = "C:\\Windows" });
        folder.AssertSuccess(SetupTestCompatEndpoints.FolderWritable);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, folder.Data.ValueKind);
        Assert.Empty(Directory.GetFiles(_factory.DataPath, ".write-test-*"));

        (await CompatCalls.PostAsync(admin, "/api/v2/test/database", new { dbHost = "db.example.test", dbPassword = "synthetic" }))
            .AssertSuccess(SetupTestCompatEndpoints.DatabaseConnected);

        using var crossSite = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/test/folder", UriKind.Relative)) { Content = new StringContent("{}") };
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        (await CompatCalls.SendAsync(admin, crossSite)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/test/folder");
    }

    [Theory]
    [InlineData("present", true)]
    [InlineData("missing", false)]
    public void Writability_is_checked_with_a_file_that_is_gone_afterwards(string name, bool writable)
    {
        var folder = Path.Combine(_factory.DataPath, name);
        if (writable)
        {
            Directory.CreateDirectory(folder);
        }

        Assert.Equal(writable, SetupTestCompatEndpoints.IsWritable(folder));
        Assert.True(!writable || Directory.GetFileSystemEntries(folder).Length == 0);
    }
}
