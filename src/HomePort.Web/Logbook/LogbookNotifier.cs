using System.Collections.Concurrent;
using System.Globalization;
using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Logbook;

/// <summary>
/// Sends the Logbook's alerts through security alert delivery (docs/logbook-events.md §9): ordinary ones once an hour
/// per (source, type, subject) and at most 10 an hour per source, when the kind's switch is on; critical ones always, at
/// most 30 an hour per source and then one summary an hour. The entries are the state, so nothing is lost by a restart.
/// </summary>
internal sealed partial class LogbookNotifier(
    IServiceScopeFactory scopes, SecurityAlertSender sender, TimeProvider time, HomePortOptions options, LogbookCaps caps,
    ILogger<LogbookNotifier> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);
    public const int HourlyLimit = 10;
    public const int CriticalHourlyLimit = 30;
    private const int Batch = 200;
    private const string EntryKey = "logbook:";
    private const string SummaryKey = "logbook:critical-summary:";

    private readonly SemaphoreSlim _gate = new(1, 1);

    // What this run handed to alert delivery and hasn't seen finish (under _gate).
    private readonly HashSet<Guid> _handed = [];

    // Sources whose critical reserve is full, and whether that was told. In memory: a restart may tell once more.
    private readonly ConcurrentDictionary<string, bool> _full = new(StringComparer.Ordinal);

    public void ReserveFull(string source) => _full.TryAdd(source, false);

    public void ReserveHasRoom(string source) => _full.TryRemove(source, out _);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ScanAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogScanFailed(logger, exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Settles the waiting alerts and returns what it queued.</summary>
    public async Task<IReadOnlyList<SecurityAlert>> ScanAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var settings = await SecurityAlertSettings.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken);
            var now = time.GetUtcNow().UtcDateTime;
            var queued = new List<SecurityAlert>();
            await LogbookSilence.CheckAsync(db, scope.ServiceProvider.GetRequiredService<SettingsStore>(), now, cancellationToken);
            await FinishAsync(db, now, queued, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            var pending = await db.LogbookEntries.Where(e => e.Notify == LogbookNotify.Pending).OrderBy(e => e.Id).Take(Batch)
                .ToListAsync(cancellationToken);
            foreach (var entry in pending)
            {
                await SettleAsync(db, settings, entry, now, queued, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }

            await SummarizeCriticalAsync(db, settings, now, queued, cancellationToken);
            SummarizeFullReserves(settings, now, queued);
            await db.SaveChangesAsync(cancellationToken);
            return queued;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SettleAsync(
        HomePortDb db, SecurityAlertSettings settings, LogbookEntry entry, DateTime now, List<SecurityAlert> queued, CancellationToken cancellationToken)
    {
        var kind = KindOf(entry.Source);
        var critical = entry.Critical is not null;
        if (!settings.AnyChannel || (!critical && !settings.IsOn(EventOf(kind))))
        {
            entry.Notify = LogbookNotify.Off;
            return;
        }

        // Up to: an alert sent while the clock ran ahead holds nothing back.
        var (since, upTo) = (now - Window, now + ClockAhead.Slack);
        var source = entry.Source;
        if (critical)
        {
            var criticalSent = await db.LogbookEntries.CountAsync(
                e => e.Source == source && e.Critical != null && (e.Notify == LogbookNotify.Sent || e.Notify == LogbookNotify.Queued) && e.Notified > since && e.Notified <= upTo,
                cancellationToken);
            if (criticalSent >= CriticalHourlyLimit)
            {
                entry.Notify = LogbookNotify.Capped;
                return;
            }

            entry.CountedIn = criticalSent == CriticalHourlyLimit - 1 ? entry.Id : null;
            Queue(Alert(entry, now, Last(entry)), entry, now, queued);
            return;
        }

        var type = entry.Type;
        var subject = entry.Subject;
        if (await db.LogbookEntries.AnyAsync(
                e => e.Source == source && e.Type == type && e.Subject == subject && e.Critical == null &&
                     (e.Notify == LogbookNotify.Sent || e.Notify == LogbookNotify.Queued) && e.Notified > since && e.Notified <= upTo,
                cancellationToken))
        {
            entry.Notify = LogbookNotify.Held;
            return;
        }

        var alreadySent = await db.LogbookEntries.CountAsync(
            e => e.Source == source && e.Critical == null && (e.Notify == LogbookNotify.Sent || e.Notify == LogbookNotify.Queued) && e.Notified > since && e.Notified <= upTo,
            cancellationToken);
        if (alreadySent >= HourlyLimit)
        {
            entry.Notify = LogbookNotify.Capped;
            return;
        }

        // What was held or capped since is counted in this one, once.
        var counted = await db.LogbookEntries
            .Where(e => e.Source == source && e.Critical == null &&
                        (e.Notify == LogbookNotify.Capped || (e.Notify == LogbookNotify.Held && e.Type == type && e.Subject == subject)))
            .ToListAsync(cancellationToken);
        entry.CountedIn = alreadySent == HourlyLimit - 1 ? entry.Id : null;
        if (Queue(Alert(entry, now, More(entry, counted) + Last(entry)), entry, now, queued))
        {
            counted.ForEach(e => (e.Notify, e.CountedIn) = (LogbookNotify.Reported, entry.Id));
        }
    }

    private static string More(LogbookEntry entry, List<LogbookEntry> counted)
    {
        var alike = counted.Count(e => e.Type == entry.Type && e.Subject == entry.Subject);
        return (alike > 0 ? $" {Count(alike)} more like it were held back since the last one." : string.Empty) +
               (counted.Count > alike ? $" {Count(counted.Count - alike)} other alert(s) from it weren't sent, over the hourly limit." : string.Empty);
    }

    // The alert that reaches the source's limit says what happens to the ones after it, since nothing else may come to say so.
    // The limit looks back an hour from each alert, so there's room again within an hour, not at a set time.
    private static string Last(LogbookEntry entry) => entry.CountedIn != entry.Id ? string.Empty
        : entry.Critical is null
            ? $" That's {Count(HourlyLimit)} ordinary alerts from it within an hour, the most HomePort sends. Until there's room again, within an hour at most, " +
              "further ordinary ones are only kept in the Logbook. Critical ones are still sent."
            : $" That's {Count(CriticalHourlyLimit)} critical alerts from it within an hour, the most HomePort sends one by one. Until there's room again, " +
              "within an hour at most, further ones are kept in the Logbook and counted in a summary.";

    // Settles what was handed over in an earlier look. Anything this run didn't hand over is from before a restart, which
    // may have lost it: it's queued again, under the same id, so one the watcher's checkpoint restored isn't sent twice.
    private async Task FinishAsync(HomePortDb db, DateTime now, List<SecurityAlert> queued, CancellationToken cancellationToken)
    {
        var sending = sender.Sending();
        // True once delivery finished; null when it was queued again, which restarts its hour.
        bool? Finished(SecurityAlert alert)
        {
            if (_handed.Contains(alert.Id))
            {
                return !sending.Contains(alert.Id) && _handed.Remove(alert.Id);
            }

            if (sender.TryQueueWhenRoom(alert))
            {
                _handed.Add(alert.Id);
                queued.Add(alert);
                return null;
            }

            return false;
        }

        foreach (var entry in await db.LogbookEntries.Where(e => e.Notify == LogbookNotify.Queued).ToListAsync(cancellationToken))
        {
            var counted = await db.LogbookEntries.Where(e => e.CountedIn == entry.Id && e.Id != entry.Id).ToListAsync(cancellationToken);
            var finished = Finished(Alert(entry, now, More(entry, counted) + Last(entry)));
            (entry.Notify, entry.Notified) = (finished == true ? LogbookNotify.Sent : entry.Notify, finished is null ? now : entry.Notified);
        }

        var summed = await db.LogbookEntries.Where(e => e.Notify == LogbookNotify.Reporting).ToListAsync(cancellationToken);
        foreach (var group in summed.GroupBy(e => e.Source))
        {
            var finished = Finished(Summary(group.Key, [.. group], now));
            foreach (var entry in group)
            {
                (entry.Notify, entry.Notified) = (finished == true ? LogbookNotify.Reported : entry.Notify, finished is null ? now : entry.Notified);
            }
        }
    }

    // One summary an hour per source of the critical alerts over the limit.
    private async Task SummarizeCriticalAsync(
        HomePortDb db, SecurityAlertSettings settings, DateTime now, List<SecurityAlert> queued, CancellationToken cancellationToken)
    {
        if (!settings.AnyChannel)
        {
            return;
        }

        var (since, upTo) = (now - Window, now + ClockAhead.Slack);
        var sources = await db.LogbookEntries.Where(e => e.Critical != null && e.Notify == LogbookNotify.Capped)
            .Select(e => e.Source).Distinct().ToListAsync(cancellationToken);
        foreach (var source in sources)
        {
            if (await db.LogbookEntries.AnyAsync(
                    e => e.Source == source && e.Critical != null &&
                         (e.Notify == LogbookNotify.Reporting || (e.Notify == LogbookNotify.Reported && e.Notified > since && e.Notified <= upTo)),
                    cancellationToken))
            {
                continue;
            }

            var capped = await db.LogbookEntries.Where(e => e.Source == source && e.Critical != null && e.Notify == LogbookNotify.Capped)
                .ToListAsync(cancellationToken);
            // Which entries the summary counts is saved before it's queued, so a restart rebuilds the same one.
            capped.ForEach(e => (e.Notify, e.Notified) = (LogbookNotify.Reporting, now));
            await db.SaveChangesAsync(cancellationToken);
            var summary = Summary(source, capped, now);
            if (sender.TryQueueWhenRoom(summary))
            {
                _handed.Add(summary.Id);
                queued.Add(summary);
            }
            else
            {
                capped.ForEach(e => (e.Notify, e.Notified) = (LogbookNotify.Capped, null));
            }
        }
    }

    private SecurityAlert Summary(string source, List<LogbookEntry> entries, DateTime now)
    {
        var kind = KindOf(source);
        return new SecurityAlert(EventOf(kind), $"{AppName(kind)}: {Count(entries.Count)} critical alert(s) not sent",
            $"{AppName(kind)} ({Install(source)}) reported more than {Count(CriticalHourlyLimit)} critical alerts in an hour; {Count(entries.Count)} weren't sent " +
            $"one by one. {Where()}", now, SummaryKey + source) { Id = IdOf(entries.Min(e => e.Id), summary: true), Privileged = true, Count = entries.Count };
    }

    // "Critical backlog full", once each time a source's reserve fills (§7.2).
    private void SummarizeFullReserves(SecurityAlertSettings settings, DateTime now, List<SecurityAlert> queued)
    {
        if (!settings.AnyChannel)
        {
            return;
        }

        foreach (var (source, _) in _full.Where(s => !s.Value))
        {
            var kind = KindOf(source);
            var alert = new SecurityAlert(EventOf(kind), $"{AppName(kind)}: critical backlog full",
                $"{AppName(kind)} ({Install(source)}) has {Count(caps.Critical)} critical events in 7 days, which is all HomePort keeps. " +
                $"New ones wait at {AppName(kind)} until older ones age out. {Where()}", now, "logbook:critical-full:" + source) { Privileged = true };
            if (sender.TryQueueWhenRoom(alert))
            {
                queued.Add(alert);
                _full.TryUpdate(source, true, false);
            }
        }
    }

    // A critical alert with no room stays pending for the next look; an ordinary one is counted by the sender.
    private bool Queue(SecurityAlert alert, LogbookEntry entry, DateTime now, List<SecurityAlert> queued)
    {
        if (entry.Critical is null ? !sender.TryQueue(alert) : !sender.TryQueueWhenRoom(alert))
        {
            if (entry.Critical is null)
            {
                (entry.Notify, entry.Notified) = (LogbookNotify.Sent, now);
            }

            return false;
        }

        (entry.Notify, entry.Notified) = (LogbookNotify.Queued, now);
        _handed.Add(alert.Id);
        queued.Add(alert);
        return true;
    }

    private SecurityAlert Alert(LogbookEntry entry, DateTime now, string more)
    {
        var kind = KindOf(entry.Source);
        var critical = entry.Critical is not null;
        // HomePort's words and checked fields only (§9): never the source's name, subject, data or link.
        return new(EventOf(kind), $"{AppName(kind)} reported {(critical ? "a critical " : "an ")}alert",
            $"{AppName(kind)} ({Install(entry.Source)}) reported {(critical ? "a critical " : "an ")}alert of type {entry.Type} at " +
            $"{entry.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC.{more} {Where(entry.Id)}",
            now, EntryKey + entry.Id.ToString(CultureInfo.InvariantCulture)) { Id = IdOf(entry.Id, summary: false), Privileged = critical };
    }

    /// <summary>
    /// An alert or critical summary this sends again by itself after a restart (<see cref="FinishAsync"/>), since its
    /// entries say it isn't finished. Alert delivery never counts one it has no place for, or it would be counted and sent.
    /// </summary>
    internal static bool SendsAgain(SecurityAlert alert) =>
        alert.ThrottleKey.StartsWith(SummaryKey, StringComparison.Ordinal) ||
        (alert.ThrottleKey.StartsWith(EntryKey, StringComparison.Ordinal) && long.TryParse(alert.ThrottleKey.AsSpan(EntryKey.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _));

    // The same id every time for the same alert, so delivery knows one it already has.
    private static Guid IdOf(long entry, bool summary) => new(0x4C6F6762, (short)(summary ? 1 : 0), 0, BitConverter.GetBytes(entry));

    private string Where(long? id = null)
    {
        var path = id is null ? LogbookPages.Path : LogbookPages.Path + "/" + id.Value.ToString(CultureInfo.InvariantCulture);
        return Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var url)
            ? "See " + url.GetLeftPart(UriPartial.Path).TrimEnd('/') + path
            : "See Admin > Logbook in HomePort.";
    }

    internal static string KindOf(string source) => source[..Math.Max(0, source.IndexOf("://", StringComparison.Ordinal))];

    internal static string AppName(string kind) => kind switch
    {
        "rigging" => "Rigging",
        "ship" => "SHIP",
        _ => kind,
    };

    internal static SecurityEvent EventOf(string kind) => kind == "ship" ? SecurityEvent.ShipAlert : SecurityEvent.RiggingAlert;

    internal static string Install(string source) => source[(source.IndexOf("://", StringComparison.Ordinal) + 3)..][..8];

    private static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);

    [LoggerMessage(EventId = 790, Level = LogLevel.Warning, Message = "Logbook alerts couldn't be sent ({Error})")]
    private static partial void LogScanFailed(ILogger logger, string error);
}

/// <summary>Where the Logbook is in the admin pages.</summary>
internal static class LogbookPages
{
    public const string Path = "/admin/logbook";
}
