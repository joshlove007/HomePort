using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Certificates;

/// <summary>
/// Deletes private keys nothing needs any more: right after a change let go of one (<see cref="CertificatesAdmin"/>'s
/// callers run it), at every start and once an hour, so one a crash or a locked file left behind goes too. Signing
/// requests that waited too long go the same way.
/// <para>
/// Files the database doesn't know at all are kept for <see cref="UnknownFor"/> first: after restoring an older backup,
/// the certificates added since are among them, and undoing the restore needs them back.
/// </para>
/// </summary>
internal sealed partial class CertificateHousekeeping(
    IServiceScopeFactory scopes, CertificateFiles files, TimeProvider time, ILogger<CertificateHousekeeping> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromHours(1);

    public static readonly TimeSpan UnknownFor = TimeSpan.FromDays(30);

    /// <summary>One round. A failure is logged and tried again within the hour, never thrown: the change before it is saved.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var settings = await store.GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken);
            if (settings.Items.Count == 0 && settings.Discard.Count == 0 && !Directory.Exists(files.Folder))
            {
                return;
            }

            // Again inside the write lock: no change is half done then, so every file is either known or left over.
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await AdminWrite.RunAsync(db, async () =>
            {
                settings = await store.GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken);
                if (Clean(db, settings, time.GetUtcNow().UtcDateTime))
                {
                    await store.SaveAsync(CertificateSettings.Section, settings, cancellationToken);
                }

                return null;
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or DbUpdateException or JsonException)
        {
            LogFailed(logger, exception.GetType().Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunAsync(stoppingToken);
                await Task.Delay(Tick, time, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Returns whether the settings changed.
    private bool Clean(HomePortDb db, CertificateSettings settings, DateTime now)
    {
        var changed = false;
        foreach (var item in settings.Items.ToList())
        {
            if (item.Pending is { } pending && pending.Expires <= now)
            {
                settings.Discard[pending.File] = now;
                item.Pending = null;
                if (item.Current is null && item.Previous is null)
                {
                    settings.Items.Remove(item);
                }

                db.AuditLog.Add(new AuditEntry { Time = now, Action = "certificate.request-expired", Detail = $"Certificate '{item.Id}': the signing request waited too long; deleted its key" });
                changed = true;
            }
        }

        files.DeleteHalfWritten();
        var needed = settings.Items.SelectMany(item => item.Files()).ToHashSet(StringComparer.Ordinal);
        var here = files.List();
        foreach (var file in here.Where(file => !needed.Contains(file)))
        {
            changed |= settings.Discard.TryAdd(file, now + UnknownFor);
        }

        foreach (var (file, due) in settings.Discard.ToList())
        {
            if (needed.Contains(file) || !here.Contains(file) || (due <= now && files.Delete(file)))
            {
                settings.Discard.Remove(file);
                changed = true;
            }
            else if (due <= now)
            {
                LogKeptFile(logger, file);
            }
        }

        return changed;
    }

    [LoggerMessage(EventId = 2610, Level = LogLevel.Warning, Message = "Cleaning up certificate files failed ({Reason}); trying again within the hour")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 2611, Level = LogLevel.Warning, Message = "The files of a removed certificate, {File}, couldn't be deleted from the tls folder; trying again within the hour")]
    private static partial void LogKeptFile(ILogger logger, string file);
}
