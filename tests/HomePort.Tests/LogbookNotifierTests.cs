using System.Text;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Logbook;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Logbook;

/// <summary>Logbook alert notifications (docs/logbook-events.md §9).</summary>
public sealed class LogbookNotifierTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public LogbookNotifierTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string Source() => "rigging://" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task Repeats_are_held_and_counted_in_the_next_one_and_each_source_is_capped()
    {
        await ChannelAsync();
        var source = Source();
        var first = await AddAsync(source, "host/a");
        var repeat = await AddAsync(source, "host/a");
        for (var i = 0; i < LogbookNotifier.HourlyLimit - 1; i++)
        {
            await AddAsync(source, "host/other" + i);
        }

        var over = await AddAsync(source, "host/over");
        await Notifier.ScanAsync(Cancel);

        Assert.Equal(LogbookNotify.Sent, await StateAsync(first));
        Assert.Equal(LogbookNotify.Held, await StateAsync(repeat));
        Assert.Equal(LogbookNotify.Capped, await StateAsync(over));

        // An hour on, the next alert like the first says what was held and capped.
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Source == source)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Notified, e => e.Notified == null ? null : DateTime.UtcNow.AddHours(-2)), Cancel));
        var next = await AddAsync(source, "host/a");
        var sent = await Notifier.ScanAsync(Cancel);

        var alert = Assert.Single(sent, a => a.ThrottleKey == "logbook:" + next);
        Assert.Contains("1 more like it", alert.Text, StringComparison.Ordinal);
        Assert.Contains("1 other alert(s)", alert.Text, StringComparison.Ordinal);
        Assert.StartsWith("Rigging (" + LogbookNotifier.Install(source) + ") reported an alert of type io.rigging.exposure.changed.v1", alert.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("host/a", alert.Text, StringComparison.Ordinal);
        Assert.Equal(LogbookNotify.Reported, await StateAsync(repeat));
    }

    [Fact]
    public async Task A_kinds_switch_silences_ordinary_alerts_but_never_critical_ones()
    {
        await ChannelAsync(rigging: false);
        var source = Source();
        var ordinary = await AddAsync(source, "a");
        var critical = await AddAsync(source, "b", critical: "tier0");

        var sent = await Notifier.ScanAsync(Cancel);

        Assert.Equal(LogbookNotify.Off, await StateAsync(ordinary));
        Assert.Equal(LogbookNotify.Sent, await StateAsync(critical));
        Assert.True(Assert.Single(sent, a => a.ThrottleKey == "logbook:" + critical).Privileged);
        await ChannelAsync();
    }

    [Fact]
    public void A_data_link_only_ever_points_into_the_source()
    {
        static byte[] Body(string link) => Encoding.UTF8.GetBytes("{\"data\":{\"link\":\"" + link + "\"}}");

        Assert.Equal("https://rigging.example.com/apps/1", LogbookPage.Link(Body("/apps/1"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("//evil.example.com"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("apps"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("/a?u=javascript:1"), "https://rigging.example.com"));
    }

    private LogbookNotifier Notifier => _factory.Services.GetRequiredService<LogbookNotifier>();

    private async Task ChannelAsync(bool rigging = true)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = new SecurityAlertSettings { AlertsFromRigging = rigging };
        settings.Ntfy.Enabled = true;
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(SecurityAlertSettings.Section, settings, Cancel);
    }

    private async Task<long> AddAsync(string source, string subject, string? critical = null)
    {
        var entry = new LogbookEntry
        {
            Source = source, EventId = Guid.NewGuid().ToString("N"), Type = "io.rigging.exposure.changed.v1", Subject = subject,
            Time = DateTime.UtcNow, Received = DateTime.UtcNow, Severity = "alert", Critical = critical, Body = "{\"data\":{}}"u8.ToArray(),
            KeyId = "k", Signature = "s", Notify = LogbookNotify.Pending,
        };
        await _factory.UpdateAsync(async db =>
        {
            db.LogbookEntries.Add(entry);
            await db.SaveChangesAsync(Cancel);
        });
        return entry.Id;
    }

    private Task<LogbookNotify> StateAsync(long id) =>
        _factory.QueryAsync(db => db.LogbookEntries.Where(e => e.Id == id).Select(e => e.Notify).SingleAsync(Cancel));
}
