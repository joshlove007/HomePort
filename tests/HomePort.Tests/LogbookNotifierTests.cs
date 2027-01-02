using System.Text;
using HomePort.Data;
using HomePort.Web.Components.Admin;
using HomePort.Web.Logbook;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Logbook;

/// <summary>Logbook alert notifications (docs/logbook-events.md §9).</summary>
public sealed class LogbookNotifierTests : IClassFixture<SecurityAlertsFixture>
{
    // A stopped clock, so only the test's own calls settle anything.
    private readonly SecurityAlertsFixture _fixture;
    private readonly HomePortFactory _factory;

    public LogbookNotifierTests(SecurityAlertsFixture fixture) => (_fixture, _factory) = (fixture, fixture.Factory);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private DateTime Now => _fixture.Clock.GetUtcNow().UtcDateTime;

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
        await DeliverAsync();

        Assert.Equal(LogbookNotify.Sent, await StateAsync(first));
        Assert.Equal(LogbookNotify.Held, await StateAsync(repeat));
        Assert.Equal(LogbookNotify.Capped, await StateAsync(over));

        // An hour on, the next alert like the first says what was held and capped.
        var earlier = Now.AddHours(-2);
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Source == source && e.Notified != null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Notified, earlier), Cancel));
        var next = await AddAsync(source, "host/a");
        var sent = await DeliverAsync();

        var alert = Assert.Single(sent, a => a.ThrottleKey == "logbook:" + next);
        Assert.Contains("1 more like it", alert.Text, StringComparison.Ordinal);
        Assert.Contains("1 other alert(s)", alert.Text, StringComparison.Ordinal);
        Assert.StartsWith("Rigging (" + LogbookNotifier.Install(source) + ") reported an alert of type io.rigging.exposure.changed.v1", alert.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("host/a", alert.Text, StringComparison.Ordinal);
        Assert.Equal(LogbookNotify.Reported, await StateAsync(repeat));
    }

    [Fact]
    public async Task Each_weakened_setting_is_notified_but_many_settings_cant_pass_the_hourly_limit()
    {
        await ChannelAsync();
        var source = Source();
        var proxies = await WeakenedAsync("trusted-proxies");
        var confirm = await WeakenedAsync("confirm-its-you");
        var again = await WeakenedAsync("trusted-proxies");
        await DeliverAsync();

        Assert.Equal(LogbookNotify.Sent, await StateAsync(proxies));
        Assert.Equal(LogbookNotify.Sent, await StateAsync(confirm));
        Assert.Equal(LogbookNotify.Held, await StateAsync(again));

        // HomePort doesn't know a source's settings, so made-up ones pass the deduplication. The source's limit stops them.
        var made = new List<long>();
        for (var i = 0; i < 20; i++)
        {
            made.Add(await WeakenedAsync("setting-" + (char)('a' + i)));
        }

        var sent = await DeliverAsync();

        Assert.Equal(LogbookNotifier.HourlyLimit - 2, sent.Count(a => made.Any(id => a.ThrottleKey == "logbook:" + id)));
        Assert.Equal(LogbookNotify.Capped, await StateAsync(made[^1]));

        Task<long> WeakenedAsync(string setting) => AddAsync(source, setting, type: LogbookEvent.WeakenedType);
    }

    [Fact]
    public async Task The_tenth_alert_says_more_are_held_back_and_the_first_after_the_hour_counts_them()
    {
        const string HeldBack = "That's 10 ordinary alerts from it within an hour";
        await ChannelAsync();
        var source = Source();
        // Different types and settings share the limit.
        var ids = new List<long>();
        for (var i = 0; i < 12; i++)
        {
            ids.Add(i % 2 == 0
                ? await AddAsync(source, "host/" + i)
                : await AddAsync(source, "setting-" + (char)('a' + i), type: LogbookEvent.WeakenedType));
        }

        // A repeat of the first is held by the deduplication, not the limit.
        var repeat = await AddAsync(source, "host/0");
        var sent = await DeliverAsync();

        Assert.Equal(ids.Take(10).Select(Key), sent.Where(a => a.Text.Contains(LogbookNotifier.Install(source), StringComparison.Ordinal)).Select(a => a.ThrottleKey));
        Assert.All(ids.Take(9), id => Assert.DoesNotContain(HeldBack, TextOf(sent, id), StringComparison.Ordinal));
        Assert.Contains(HeldBack, TextOf(sent, ids[9]), StringComparison.Ordinal);
        Assert.Equal(LogbookNotify.Capped, await StateAsync(ids[10]));
        Assert.Equal(LogbookNotify.Capped, await StateAsync(ids[11]));
        Assert.Equal(LogbookNotify.Held, await StateAsync(repeat));

        // A run that stopped before delivering the tenth says it again, also when the others are long past by then; the
        // ninth still doesn't.
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => ids.Take(8).Contains(e.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Notified, Now.AddHours(-2)), Cancel));
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Id == ids[8] || e.Id == ids[9])
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Notify, LogbookNotify.Queued), Cancel));
        sent = await DeliverAsync();
        Assert.DoesNotContain(HeldBack, TextOf(sent, ids[8]), StringComparison.Ordinal);
        Assert.Contains(HeldBack, TextOf(sent, ids[9]), StringComparison.Ordinal);

        // The hour passes and the source sends nothing more: nobody is told the number.
        var earlier = Now.AddHours(-2);
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Source == source && e.Notified != null)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Notified, earlier), Cancel));
        Assert.DoesNotContain(await DeliverAsync(), a => a.Text.Contains(LogbookNotifier.Install(source), StringComparison.Ordinal));

        // The next one, of yet another type, counts both that were over the limit, whatever their type, and says it once.
        var next = await AddAsync(source, "host/next", type: "io.rigging.signin.failures.v1");
        var later = await AddAsync(source, "host/later");
        sent = await DeliverAsync();
        Assert.Contains(" 2 other alert(s) from it weren't sent", TextOf(sent, next), StringComparison.Ordinal);
        Assert.DoesNotContain(HeldBack, TextOf(sent, next), StringComparison.Ordinal);
        Assert.DoesNotContain("weren't sent", TextOf(sent, later), StringComparison.Ordinal);

        // After a restart, the one that was counting still counts the same.
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Id == next).ExecuteUpdateAsync(s => s.SetProperty(e => e.Notify, LogbookNotify.Queued), Cancel));
        Assert.Contains(" 2 other alert(s) from it weren't sent", TextOf(await DeliverAsync(), next), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_limit_looks_back_an_hour_so_the_next_alert_goes_out_when_the_oldest_is_past_it()
    {
        await ChannelAsync();
        var source = Source();
        var ids = new List<long>();
        for (var i = 0; i <= LogbookNotifier.HourlyLimit; i++)
        {
            ids.Add(await AddAsync(source, "host/" + i));
        }

        await DeliverAsync();
        Assert.Equal(LogbookNotify.Capped, await StateAsync(ids[^1]));
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Id == ids[0]).ExecuteUpdateAsync(s => s.SetProperty(e => e.Notified, Now.AddHours(-2)), Cancel));

        // One place is free: it takes it, counts the one that wasn't sent and is the tenth again.
        var next = await AddAsync(source, "host/next");
        var over = await AddAsync(source, "host/over");
        var text = TextOf(await DeliverAsync(), next);

        Assert.Contains(" 1 other alert(s) from it weren't sent", text, StringComparison.Ordinal);
        Assert.Contains("That's 10 ordinary alerts from it within an hour", text, StringComparison.Ordinal);
        Assert.Equal(LogbookNotify.Capped, await StateAsync(over));
    }

    [Fact]
    public async Task The_thirtieth_critical_alert_says_the_rest_are_only_summed_up()
    {
        const string Summed = "That's 30 critical alerts from it within an hour";
        await ChannelAsync();
        var source = Source();
        var ids = new List<long>();
        for (var i = 0; i <= LogbookNotifier.CriticalHourlyLimit; i++)
        {
            ids.Add(await AddAsync(source, "c" + i, critical: "tier0"));
        }

        var sent = await DeliverAsync();

        Assert.DoesNotContain(Summed, TextOf(sent, ids[^3]), StringComparison.Ordinal);
        Assert.Contains(Summed, TextOf(sent, ids[^2]), StringComparison.Ordinal);
        // The one over it is told right away, without waiting for another.
        Assert.Equal(1, Assert.Single(sent, a => a.ThrottleKey == "logbook:critical-summary:" + source).Count);
    }

    private static string Key(long id) => "logbook:" + id;

    private static string TextOf(IReadOnlyList<SecurityAlert> sent, long id) => Assert.Single(sent, a => a.ThrottleKey == Key(id)).Text;

    [Fact]
    public async Task An_alert_sent_while_the_clock_ran_ahead_holds_nothing_back()
    {
        await ChannelAsync();
        var source = Source();
        var critical = new List<long>();
        await AddAsync(source, "host/a");
        for (var i = 0; i < LogbookNotifier.HourlyLimit - 1; i++)
        {
            await AddAsync(source, "host/other" + i);
        }

        for (var i = 0; i < LogbookNotifier.CriticalHourlyLimit; i++)
        {
            await AddAsync(source, "c" + i, critical: "tier0");
        }

        var reported = await AddAsync(source, "summed", critical: "tier0", state: LogbookNotify.Reported);
        await DeliverAsync();
        await NotifiedAsync(Now.AddDays(40));

        var repeat = await AddAsync(source, "host/a");
        for (var i = 0; i < LogbookNotifier.CriticalHourlyLimit + 1; i++)
        {
            critical.Add(await AddAsync(source, "d" + i, critical: "tier0"));
        }

        var sent = await DeliverAsync();

        // Neither the repeat, nor the hourly limits, nor the hourly summary wait for the clock.
        Assert.Equal(LogbookNotify.Sent, await StateAsync(repeat));
        Assert.Equal(LogbookNotify.Sent, await StateAsync(critical[^2]));
        Assert.Equal(LogbookNotify.Reported, await StateAsync(critical[^1]));
        Assert.Contains(sent, a => a.ThrottleKey == "logbook:critical-summary:" + source);

        // A few minutes ahead still count.
        await NotifiedAsync(Now.AddMinutes(3));
        var held = await AddAsync(source, "host/a");
        await DeliverAsync();
        Assert.Equal(LogbookNotify.Held, await StateAsync(held));

        Task NotifiedAsync(DateTime at) => _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Source == source && (e.Notified != null || e.Id == reported))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Notified, at), Cancel));
    }

    [Fact]
    public async Task A_kinds_switch_silences_ordinary_alerts_but_never_critical_ones()
    {
        await ChannelAsync(rigging: false);
        var source = Source();
        var ordinary = await AddAsync(source, "a");
        var critical = await AddAsync(source, "b", critical: "tier0");

        var sent = await DeliverAsync();

        Assert.Equal(LogbookNotify.Off, await StateAsync(ordinary));
        Assert.Equal(LogbookNotify.Sent, await StateAsync(critical));
        Assert.True(Assert.Single(sent, a => a.ThrottleKey == "logbook:" + critical).Privileged);
    }

    [Fact]
    public async Task An_alert_a_restart_lost_is_queued_again_and_capped_critical_ones_are_summed_up()
    {
        await ChannelAsync();
        var source = Source();
        // As a run that stopped before delivering it left it.
        var lost = await AddAsync(source, "lost", critical: "tier0", state: LogbookNotify.Queued);
        var counting = await AddAsync(source, "same", state: LogbookNotify.Queued);
        var counted = await AddAsync(source, "same", state: LogbookNotify.Reported);
        await _factory.UpdateAsync(db => db.LogbookEntries.Where(e => e.Id == counted)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CountedIn, counting), Cancel));
        var over = 0L;
        for (var i = 0; i < LogbookNotifier.CriticalHourlyLimit; i++)
        {
            over = await AddAsync(source, "c" + i, critical: "tier0");
        }

        var sent = await DeliverAsync();

        Assert.Contains(sent, a => a.ThrottleKey == "logbook:" + lost);
        Assert.Contains("1 more like it", Assert.Single(sent, a => a.ThrottleKey == "logbook:" + counting).Text, StringComparison.Ordinal);
        Assert.Equal(LogbookNotify.Sent, await StateAsync(lost));
        Assert.Equal(1, Assert.Single(sent, a => a.ThrottleKey == "logbook:critical-summary:" + source).Count);
        Assert.Equal(LogbookNotify.Reported, await StateAsync(over));
    }

    [Fact]
    public async Task An_alert_a_full_queue_leaves_out_after_a_restart_is_sent_later_and_never_counted()
    {
        await ChannelAsync();
        var source = Source();
        var ordinary = await AddAsync(source, "host/a");
        var critical = new List<long>();
        for (var i = 0; i <= LogbookNotifier.CriticalHourlyLimit; i++)
        {
            critical.Add(await AddAsync(source, "c" + i, critical: "tier0"));
        }

        // Not started: nothing leaves the queue unless the test delivers it.
        using var stopped = ActivatorUtilities.CreateInstance<SecurityAlertSender>(_factory.Services);
        using (var before = ActivatorUtilities.CreateInstance<LogbookNotifier>(_factory.Services, stopped))
        {
            await before.ScanAsync(Cancel);
        }

        string[] keys = ["logbook:" + ordinary, .. critical.Take(LogbookNotifier.CriticalHourlyLimit).Select(id => "logbook:" + id), "logbook:critical-summary:" + source];
        var saved = stopped.Checkpoint().Pending.Where(a => keys.Contains(a.ThrottleKey)).ToList();
        Assert.Equal(keys.Order(), saved.Select(a => a.ThrottleKey).Order());

        // The next run's queue is full before it takes the saved ones up. The one nobody sends again is counted.
        using var sender = ActivatorUtilities.CreateInstance<SecurityAlertSender>(_factory.Services);
        using var notifier = ActivatorUtilities.CreateInstance<LogbookNotifier>(_factory.Services, sender);
        var full = Enumerable.Range(0, SecurityAlertSender.Capacity)
            .Select(i => new SecurityAlert(SecurityEvent.AppPublic, $"Logbook restart check {i}", "Synthetic", Now, $"logbook-restart:{i}")).ToList();
        Assert.All(full, alert => Assert.True(sender.TryQueue(alert)));
        var other = new SecurityAlert(SecurityEvent.RiggingAlert, "Reserve", "Synthetic", Now, "logbook:critical-full:" + source) { Privileged = true };
        sender.Restore([.. saved, other], new Dictionary<SecurityEvent, int>());
        await notifier.ScanAsync(Cancel);

        Assert.Equal(full.Select(a => a.Id).Order(), sender.Pending().Select(a => a.Id).Order());
        Assert.Equal(new Dictionary<SecurityEvent, int> { [SecurityEvent.RiggingAlert] = 1 }, sender.Checkpoint().HeldBack);
        Assert.Equal((LogbookNotify.Queued, LogbookNotify.Queued, LogbookNotify.Reporting), (await StateAsync(ordinary), await StateAsync(critical[0]), await StateAsync(critical[^1])));

        // Once there's room, each is sent, once and under its own id, and the count is still only the other one.
        foreach (var alert in full)
        {
            await sender.DeliverAsync(alert, Cancel);
        }

        await notifier.ScanAsync(Cancel);
        var pending = sender.Pending();
        Assert.Equal(saved.Select(a => a.Id).Order(), pending.Where(a => keys.Contains(a.ThrottleKey)).Select(a => a.Id).Order());
        Assert.Equal(1, Assert.Single(pending, a => a.ThrottleKey == "held-back").Count);

        foreach (var alert in pending)
        {
            await sender.DeliverAsync(alert, Cancel);
        }

        await notifier.ScanAsync(Cancel);
        Assert.Equal((LogbookNotify.Sent, LogbookNotify.Sent, LogbookNotify.Reported), (await StateAsync(ordinary), await StateAsync(critical[0]), await StateAsync(critical[^1])));
        Assert.Empty(sender.Checkpoint().HeldBack);
    }

    [Fact]
    public void A_data_link_only_ever_points_into_the_source()
    {
        static byte[] Body(string link) => Encoding.UTF8.GetBytes("{\"data\":{\"link\":\"" + link + "\"}}");

        Assert.Equal("https://rigging.example.com/apps/1", LogbookPage.Link(Body("/apps/1"), "https://rigging.example.com"));
        Assert.Equal("https://rigging.example.com/hosts/9a1c3e5f7b2d4a6c8e0f", LogbookPage.Link(Body("/hosts/9a1c3e5f7b2d4a6c8e0f"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("//evil.example.com"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("apps"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("/a?u=javascript:1"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("/reset?token=x1"), "https://rigging.example.com"));
        Assert.Null(LogbookPage.Link(Body("/reset?to%6ben=x1"), "https://rigging.example.com"));
    }

    [Fact]
    public void Shown_data_masks_secrets_value_by_value()
    {
        var shown = LogbookPage.Data("""{"data":{"password":{"was":"household-password"},"note":"token=abc123","url":"/r?to%6ben=hunter22","app":"a+b","Abcdef0123456789Abcdef0123456789":1}}"""u8.ToArray());

        Assert.DoesNotContain("hunter22", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Abcdef0123456789", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("household-password", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", shown, StringComparison.Ordinal);
        Assert.Contains("a+b", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Shown_data_hides_disguised_names_and_untrusted_text_and_escapes_the_rest()
    {
        static string Show(string type, string data) => LogbookPage.Data(Encoding.UTF8.GetBytes($$"""{"type":"{{type}}","data":{{data}}}"""));

        var weakened = Show(LogbookEvent.WeakenedType, """{"setting":"confirm-its-you","by":"al\u202Eex","before":"second-step","after":"password-only"}""");
        Assert.Contains($"\"by\": \"{LogbookText.Unusual}\"", weakened, StringComparison.Ordinal);
        Assert.Contains("\"setting\": \"confirm-its-you\"", weakened, StringComparison.Ordinal);
        Assert.Contains("\"after\": \"password-only\"", weakened, StringComparison.Ordinal);
        Assert.Contains("\"by\": \"alex\"", Show(LogbookEvent.WeakenedType, """{"by":"alex"}"""), StringComparison.Ordinal);

        // Stored before HomePort checked the type.
        Assert.Contains("\"by\": 7", Show(LogbookEvent.WeakenedType, """{"by":7}"""), StringComparison.Ordinal);

        // In a type HomePort doesn't know, any string may hold a line break: it's shown, escaped (§9).
        var unknown = Show("io.rigging.test.unknown.v1", """{"by":"al\u202Eex","note":" one\ntwo\tthree","tag":"\uDB40\uDC01","c":{"untrusted":"a\nb"}}""");
        Assert.Contains("""al\u202Eex""", unknown, StringComparison.Ordinal);
        Assert.Contains("""" one\ntwo\tthree"""", unknown, StringComparison.Ordinal);
        Assert.Contains("""\uDB40\uDC01""", unknown, StringComparison.Ordinal);
        Assert.Contains($"\"untrusted\": \"{LogbookText.Unusual}\"", unknown, StringComparison.Ordinal);
    }

    // One look that queues, and one after delivery that settles. Returns what the first queued.
    private async Task<IReadOnlyList<SecurityAlert>> DeliverAsync()
    {
        var notifier = _factory.Services.GetRequiredService<LogbookNotifier>();
        var sender = _factory.Services.GetRequiredService<SecurityAlertSender>();
        var queued = await notifier.ScanAsync(Cancel);
        foreach (var alert in queued)
        {
            await sender.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromSeconds(30), Cancel);
        }

        await notifier.ScanAsync(Cancel);
        return queued;
    }

    private async Task ChannelAsync(bool rigging = true)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = new SecurityAlertSettings { AlertsFromRigging = rigging };
        settings.Ntfy.Enabled = true;
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(SecurityAlertSettings.Section, settings, Cancel);
    }

    private async Task<long> AddAsync(string source, string subject, string? critical = null, LogbookNotify state = LogbookNotify.Pending,
        string type = "io.rigging.exposure.changed.v1")
    {
        var entry = new LogbookEntry
        {
            Source = source, EventId = Guid.NewGuid().ToString("N"), Type = type, Subject = subject,
            Time = Now, Received = Now, Severity = "alert", Critical = critical, Body = "{\"data\":{}}"u8.ToArray(),
            KeyId = "k", Signature = "s", Notify = state, Notified = state == LogbookNotify.Queued ? Now : null,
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
