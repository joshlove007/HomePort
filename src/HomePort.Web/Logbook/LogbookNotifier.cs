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
    IServiceScopeFactory scopes, SecurityAlertSender sender, TimeProvider time, HomePortOptions options, ILogger<LogbookNotifier> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);
    public const int HourlyLimit = 10;
    public const int CriticalHourlyLimit = 30;
    private const int Batch = 200;

    private readonly SemaphoreSlim _gate = new(1, 1);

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
                catch (Exception exception) when (exception is not OperationCanceledException && exception is not OutOfMemoryException)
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

        var since = now - Window;
        var source = entry.Source;
        if (critical)
        {
            if (await db.LogbookEntries.CountAsync(
                    e => e.Source == source && e.Critical != null && e.Notify == LogbookNotify.Sent && e.Notified > since, cancellationToken) >= CriticalHourlyLimit)
            {
                entry.Notify = LogbookNotify.Capped;
                return;
            }

            Queue(Alert(entry, kind, now, $"{AppName(kind)} reported a critical alert", string.Empty, critical: true), entry, now, queued);
            return;
        }

        var type = entry.Type;
        var subject = entry.Subject;
        if (await db.LogbookEntries.AnyAsync(
                e => e.Source == source && e.Type == type && e.Subject == subject && e.Critical == null && e.Notify == LogbookNotify.Sent && e.Notified > since,
                cancellationToken))
        {
            entry.Notify = LogbookNotify.Held;
            return;
        }

        if (await db.LogbookEntries.CountAsync(
                e => e.Source == source && e.Critical == null && e.Notify == LogbookNotify.Sent && e.Notified > since, cancellationToken) >= HourlyLimit)
        {
            entry.Notify = LogbookNotify.Capped;
            return;
        }

        // What was held or capped since is counted in this one, once.
        var held = await db.LogbookEntries
            .Where(e => e.Source == source && e.Type == type && e.Subject == subject && e.Critical == null && e.Notify == LogbookNotify.Held)
            .ToListAsync(cancellationToken);
        var capped = await db.LogbookEntries.Where(e => e.Source == source && e.Critical == null && e.Notify == LogbookNotify.Capped)
            .ToListAsync(cancellationToken);
        var more = (held.Count > 0 ? $" {Count(held.Count)} more like it were held back since the last one." : string.Empty) +
                   (capped.Count > 0 ? $" {Count(capped.Count)} other alert(s) from it weren't sent, over the hourly limit." : string.Empty);
        if (Queue(Alert(entry, kind, now, $"{AppName(kind)} reported an alert", more, critical: false), entry, now, queued))
        {
            held.Concat(capped).ToList().ForEach(e => e.Notify = LogbookNotify.Reported);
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

        var since = now - Window;
        var sources = await db.LogbookEntries.Where(e => e.Critical != null && e.Notify == LogbookNotify.Capped)
            .Select(e => e.Source).Distinct().ToListAsync(cancellationToken);
        foreach (var source in sources)
        {
            if (await db.LogbookEntries.AnyAsync(e => e.Source == source && e.Critical != null && e.Notify == LogbookNotify.Reported && e.Notified > since, cancellationToken))
            {
                continue;
            }

            var capped = await db.LogbookEntries.Where(e => e.Source == source && e.Critical != null && e.Notify == LogbookNotify.Capped)
                .ToListAsync(cancellationToken);
            var kind = KindOf(source);
            var summary = new SecurityAlert(EventOf(kind), $"{AppName(kind)}: {Count(capped.Count)} critical alert(s) not sent",
                $"{AppName(kind)} ({Install(source)}) reported more than {Count(CriticalHourlyLimit)} critical alerts in an hour; {Count(capped.Count)} weren't sent " +
                $"one by one. {Where()}", now, "logbook:critical-summary:" + source) { Privileged = true, Count = capped.Count };
            if (sender.TryQueueWhenRoom(summary))
            {
                queued.Add(summary);
                capped.ForEach(e => (e.Notify, e.Notified) = (LogbookNotify.Reported, now));
            }
        }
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
                $"{AppName(kind)} ({Install(source)}) has {Count(LogbookIntake.CriticalCap)} critical events in 7 days, which is all HomePort keeps. " +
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
        var sent = entry.Critical is null ? sender.TryQueue(alert) : sender.TryQueueWhenRoom(alert);
        if (!sent && entry.Critical is not null)
        {
            return false;
        }

        (entry.Notify, entry.Notified) = (LogbookNotify.Sent, now);
        if (sent)
        {
            queued.Add(alert);
        }

        return sent;
    }

    private SecurityAlert Alert(LogbookEntry entry, string kind, DateTime now, string title, string more, bool critical) =>
        // HomePort's words and checked fields only (§9): never the source's name, subject, data or link.
        new(EventOf(kind), title,
            $"{AppName(kind)} ({Install(entry.Source)}) reported {(critical ? "a critical " : "an ")}alert of type {entry.Type} at " +
            $"{entry.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC.{more} {Where(entry.Id)}",
            now, "logbook:" + entry.Id.ToString(CultureInfo.InvariantCulture)) { Privileged = critical };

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

    private static SecurityEvent EventOf(string kind) => kind == "ship" ? SecurityEvent.ShipAlert : SecurityEvent.RiggingAlert;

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
