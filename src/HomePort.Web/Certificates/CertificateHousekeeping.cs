using HomePort.Data;
using HomePort.Web.Admin;

namespace HomePort.Web.Certificates;

/// <summary>
/// Deletes private keys nothing needs any more: right after a change let go of one (<see cref="CertificatesAdmin"/>'s
/// callers run it), at every start and once an hour, so one a crash or a locked file left behind goes too. Signing
/// requests that waited too long go the same way. Each round also looks whether a certificate needs attention
/// (<see cref="CertificateWatch"/>).
/// <para>
/// A key the database doesn't know is never deleted right away: after restoring an older backup, the certificates added
/// since are among those, and undoing the restore needs them back. It's moved to a folder with the date, comes back by
/// itself when the database knows it again, and is deleted once HomePort has run on <see cref="UnknownDays"/> more days. They're
/// counted in the file system: a restore brings back a database with old dates, and a clock can be wrong.
/// </para>
/// </summary>
internal sealed partial class CertificateHousekeeping(
    IServiceScopeFactory scopes, CertificateFiles files, TimeProvider time, ILogger<CertificateHousekeeping> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromHours(1);

    public const int UnknownDays = 30;

    /// <summary>A change's clean-up runs right after it. A mark older than this may have come with a restored backup.</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromDays(1);

    /// <summary>After every change to the certificates and every round, whether or not it worked.</summary>
    public event Action? Ran;

    /// <summary>
    /// One round. A failure, whatever it is, is logged and tried again within the hour, never thrown: the change before it is
    /// saved, and an exception out of a background service would stop HomePort.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            var settings = await store.GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken);
            if (settings.Items.Count > 0 || settings.Discard.Count > 0 || Directory.Exists(files.Folder))
            {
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

            await CertificateWatch.RunAsync(scope.ServiceProvider, time.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, exception.GetType().Name);
        }
        finally
        {
            Ran?.Invoke();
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
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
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
                settings.LetRequest(pending, files, now);
                (item.Pending, item.LastRefusal) = (null, null);
                if (item.Current is null && item.Previous is null)
                {
                    settings.Items.Remove(item);
                }

                db.AuditLog.Add(new AuditEntry { Time = now, Action = "certificate.request-expired", Detail = $"Certificate '{item.Id}': the signing request waited too long, so HomePort dropped it" });
                changed = true;
            }
        }

        files.DeleteHalfWritten();
        var needed = settings.Items.SelectMany(item => item.Files()).ToHashSet(StringComparer.Ordinal);
        foreach (var file in needed.Where(file => Moves(() => files.BringBack(file))))
        {
            LogBack(logger, file);
        }

        var here = files.List();
        foreach (var (file, since) in settings.Discard.ToList())
        {
            if (needed.Contains(file) || !here.Contains(file) || (now - since).Duration() > FreshFor || files.Delete(file))
            {
                settings.Discard.Remove(file);
                changed = true;
            }
            else
            {
                LogKeptFile(logger, file);
            }
        }

        foreach (var file in files.List().Where(file => !needed.Contains(file) && !settings.Discard.ContainsKey(file)))
        {
            if (Moves(() => files.SetAside(file, now)))
            {
                LogAside(logger, file, UnknownDays);
            }
        }

        Moves(() =>
        {
            files.AgeAside(now, UnknownDays);
            return true;
        });
        return changed;
    }

    // One file that can't be moved doesn't hold up the rest.
    private bool Moves(Func<bool> move)
    {
        try
        {
            return move();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogFailed(logger, exception.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(EventId = 2610, Level = LogLevel.Warning, Message = "Cleaning up certificate files failed ({Reason}); trying again within the hour")]
    private static partial void LogFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 2612, Level = LogLevel.Warning, Message =
        "Moved a private key no certificate here uses, {File}, to today's aside- folder in the tls folder. That's normal after " +
        "restoring a backup: undoing the restore brings it back. It's deleted once HomePort has run on {Days} more days")]
    private static partial void LogAside(ILogger logger, string file, int days);

    [LoggerMessage(EventId = 2613, Level = LogLevel.Information, Message = "A certificate uses the key {File} again, so it's back from its aside- folder")]
    private static partial void LogBack(ILogger logger, string file);

    [LoggerMessage(EventId = 2611, Level = LogLevel.Warning, Message = "The files of a removed certificate, {File}, couldn't be deleted from the tls folder; trying again within the hour")]
    private static partial void LogKeptFile(ILogger logger, string file);
}
