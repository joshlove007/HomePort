using System.Net;
using System.Text;
using HomePort.Data;
using HomePort.Tests.SelfService;
using HomePort.Web.Mail;
using HomePort.Web.Plugins.ShuckStop;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Plugins;

/// <summary>The ShuckStop plugin: reading the deal feed, matching the watched drives, emailing each deal once.</summary>
public sealed class ShuckStopTests : IClassFixture<StubPluginNetwork>, IAsyncLifetime
{
    private const string RunPath = "/api/v2/plugins/shuck-stop/run";

    private const string Feed = """
        {"deals":[
          {"id":"d1","title":"WD easystore 14TB External\u0007","family":"easystore","capacityTb":14,"price":179.99,"currency":"USD","retailer":"Shop","url":"https://shop.example.test/d1"},
          {"id":"d2","title":"WD My Book 14TB","family":"My Book","capacity":"14TB","price":199,"url":"https://shop.example.test/d2"},
          {"id":"d3","title":"WD easystore 8TB","family":"easystore","capacityTb":8,"price":119},
          {"id":"d4","title":"WD Elements 14TB","capacity":"14 TB","url":"javascript:alert(1)"},
          {"id":"d5","title":"Mystery drive","family":"other","capacityTb":14}
        ]}
        """;

    private readonly StubPluginNetwork _network;
    private readonly FakeSmtpServer _smtp = new();

    public ShuckStopTests(StubPluginNetwork network) => _network = network;

    private HomePortFactory Factory => _network.Factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _smtp.DisposeAsync();

    [Fact]
    public void The_feed_is_read_as_untrusted_text()
    {
        var deals = ShuckStopRunner.Parse(Encoding.UTF8.GetBytes(Feed));

        Assert.Equal(["d1", "d2", "d3", "d4"], deals.Select(d => d.Id));
        Assert.Equal(("WD easystore 14TB External", "easystore", 14, 179.99m), (deals[0].Title, deals[0].Family, deals[0].CapacityTb, deals[0].Price));
        Assert.Equal(("my-book", 14), (deals[1].Family, deals[1].CapacityTb));
        Assert.Equal("elements", deals[3].Family);
        Assert.Null(deals[3].Url);
        Assert.Equal(2, ShuckStopRunner.Parse(Encoding.UTF8.GetBytes("""[{"title":"WD easystore 18TB","capacityTb":18},{"title":"easystore 18TB","capacityTb":18}]""")).Count);
    }

    [Fact]
    public async Task New_deals_on_watched_drives_are_emailed_once()
    {
        await SaveAsync(MailSettings.Section, new MailSettings
        {
            Host = "127.0.0.1",
            Port = _smtp.Port,
            Security = MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        });
        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings
        {
            Enabled = true,
            FeedUrl = "https://deals.example.test/feed.json",
            Emails = "deals@example.test",
            Easystore = true,
            Tb14 = true,
        });
        _network.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed, Encoding.UTF8, "application/json") };
        using var admin = await SignInAsync(GroupLevels.CoAdmin);

        var first = await CompatCalls.GetAsync(admin, RunPath);
        var mail = await _smtp.WaitForAsync(m => m.To == "deals@example.test");
        await WaitForSentAsync("deals@example.test", "d1");
        var second = await CompatCalls.GetAsync(admin, RunPath);

        first.AssertSuccess("ShuckStop ran");
        Assert.Equal((4, 1, 1, 1), (first.Data.GetProperty("deals").GetInt32(), first.Data.GetProperty("matches").GetInt32(),
            first.Data.GetProperty("newMatches").GetInt32(), first.Data.GetProperty("queued").GetInt32()));
        Assert.Contains("WD easystore 14TB External (14 TB), 179.99 USD at Shop", mail.Body, StringComparison.Ordinal);
        Assert.Contains("https://shop.example.test/d1", mail.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("My Book", mail.Body, StringComparison.Ordinal);
        Assert.Equal((1, 0, 0), (second.Data.GetProperty("matches").GetInt32(), second.Data.GetProperty("newMatches").GetInt32(), second.Data.GetProperty("queued").GetInt32()));
        Assert.NotEmpty(await Factory.AuditAsync("shuckstop.run"));
    }

    [Fact]
    public async Task Runs_are_for_co_admins_while_the_plugin_is_on_and_has_a_feed()
    {
        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings { Enabled = true });
        using var user = await SignInAsync(GroupLevels.User);
        using var coAdmin = await SignInAsync(GroupLevels.CoAdmin);

        var denied = await CompatCalls.GetAsync(user, RunPath);
        var noFeed = await CompatCalls.GetAsync(coAdmin, RunPath);
        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings());
        var off = await CompatCalls.GetAsync(coAdmin, RunPath);

        denied.AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        noFeed.AssertError(HttpStatusCode.Conflict, "Set the deal feed's address (http:// or https://) first");
        off.AssertSuccess(null);
        Assert.NotEmpty(await Factory.AuditAsync("shuckstop.run-failed"));
    }

    [Fact]
    public async Task A_failed_email_is_sent_again_on_the_next_run()
    {
        using (var closed = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            closed.Start();
            var deadPort = ((IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            await UseMailAsync(deadPort);
        }

        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings
        {
            Enabled = true, FeedUrl = "https://deals.example.test/feed.json", Emails = "retry@example.test", Easystore = true, Tb14 = true,
        });
        _network.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed, Encoding.UTF8, "application/json") };
        using var admin = await SignInAsync(GroupLevels.CoAdmin);
        var failuresBefore = (await Factory.AuditAsync("shuckstop.email-error")).Count;

        var failed = await CompatCalls.GetAsync(admin, RunPath);
        await WaitUntilAsync(async () => (await Factory.AuditAsync("shuckstop.email-error")).Count > failuresBefore);
        await UseMailAsync(_smtp.Port);
        var retried = await CompatCalls.GetAsync(admin, RunPath);
        var mail = await _smtp.WaitForAsync(m => m.To == "retry@example.test");
        await WaitForSentAsync("retry@example.test", "d1");
        var done = await CompatCalls.GetAsync(admin, RunPath);

        Assert.Equal((1, 1), (failed.Data.GetProperty("newMatches").GetInt32(), failed.Data.GetProperty("queued").GetInt32()));
        Assert.Equal((1, 1), (retried.Data.GetProperty("newMatches").GetInt32(), retried.Data.GetProperty("queued").GetInt32()));
        Assert.Contains("https://shop.example.test/d1", mail.Body, StringComparison.Ordinal);
        Assert.Equal((0, 0), (done.Data.GetProperty("newMatches").GetInt32(), done.Data.GetProperty("queued").GetInt32()));
    }

    [Fact]
    public async Task Runs_queued_behind_a_slow_mail_server_send_each_deal_once()
    {
        await UseMailAsync(_smtp.Port);
        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings
        {
            Enabled = true, FeedUrl = "https://deals.example.test/feed.json", Emails = "backlog@example.test", Easystore = true, Tb14 = true,
        });
        _network.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed, Encoding.UTF8, "application/json") };
        using var admin = await SignInAsync(GroupLevels.CoAdmin);
        var outbox = Factory.Services.GetRequiredService<MailOutbox>();
        var blocked = new TaskCompletionSource();
        var drained = new TaskCompletionSource();

        // The outbox sends one email at a time: hold it, so both runs queue before anything is delivered.
        Assert.True(outbox.TryQueue((_, ct) => blocked.Task.WaitAsync(ct)));
        var first = await CompatCalls.GetAsync(admin, RunPath);
        var second = await CompatCalls.GetAsync(admin, RunPath);
        Assert.True(outbox.TryQueue((_, _) => { drained.TrySetResult(); return Task.CompletedTask; }));
        blocked.SetResult();
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(30), Cancel);

        Assert.Equal((1, 1), (first.Data.GetProperty("queued").GetInt32(), second.Data.GetProperty("queued").GetInt32()));
        Assert.Single(_smtp.Messages, m => m.To == "backlog@example.test");
    }

    [Fact]
    public async Task A_deal_listed_twice_is_emailed_once()
    {
        await UseMailAsync(_smtp.Port);
        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings
        {
            Enabled = true, FeedUrl = "https://deals.example.test/feed.json", Emails = "dupes@example.test", Easystore = true, Tb14 = true,
        });
        const string Twice = """
            [{"id":"twice","title":"WD easystore 14TB","family":"easystore","capacityTb":14,"url":"https://shop.example.test/twice"},
             {"id":"twice","title":"WD easystore 14TB","family":"easystore","capacityTb":14,"url":"https://shop.example.test/twice"}]
            """;
        _network.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Twice, Encoding.UTF8, "application/json") };
        using var admin = await SignInAsync(GroupLevels.CoAdmin);

        var run = await CompatCalls.GetAsync(admin, RunPath);
        var mail = await _smtp.WaitForAsync(m => m.To == "dupes@example.test");

        Assert.Equal((1, 1), (run.Data.GetProperty("matches").GetInt32(), run.Data.GetProperty("newMatches").GetInt32()));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(mail.Body, "https://shop.example.test/twice"));
    }

    [Fact]
    public void Deals_still_in_the_feed_are_never_forgotten()
    {
        var listed = Enumerable.Range(0, ShuckStopRunner.MaxDeals).Select(i => $"live-{i}").ToList();
        var gone = Enumerable.Range(0, ShuckStopSent.Keep + 100).Select(i => $"gone-{i}").ToList();

        var kept = ShuckStopSent.Prune([.. gone, .. listed], listed.ToHashSet(StringComparer.Ordinal));

        Assert.Equal(ShuckStopRunner.MaxDeals + ShuckStopSent.Keep, kept.Count);
        Assert.Subset(kept.ToHashSet(), listed.ToHashSet());
        Assert.DoesNotContain("gone-99", kept);
        Assert.Contains("gone-100", kept);
    }

    private Task UseMailAsync(int port) => SaveAsync(MailSettings.Section, new MailSettings
    {
        Host = "127.0.0.1",
        Port = port,
        Security = MailSettings.SecurityNone,
        FromAddress = "homeport@example.test",
    });

    /// <summary>Deliveries are recorded right after the mail server took them, from the background outbox.</summary>
    private Task WaitForSentAsync(string recipient, string id) =>
        WaitUntilAsync(async () => (await Factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<ShuckStopSent>(ShuckStopSent.Section, Cancel)))
            .Has(ShuckStopSent.KeyOf(recipient), id));

    private static async Task WaitUntilAsync(Func<Task<bool>> done)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await done())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the mail outbox.");
            await Task.Delay(50, Cancel);
        }
    }

    private Task SaveAsync<T>(string section, T value)
        where T : class =>
        Factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(section, value, Cancel));

    private async Task<HttpClient> SignInAsync(int group) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync(CompatCalls.Unique($"shuck{group}"), group));
}
