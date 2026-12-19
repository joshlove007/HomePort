using System.Collections.Concurrent;
using System.Security.Cryptography;
using HomePort.Web.Hosting;

namespace HomePort.Web.Backups;

/// <summary>
/// Export archives waiting to be downloaded. The page makes the archive, then the browser fetches it once from
/// <c>/api/backups/exports/{ticket}</c>: the ticket is random, only works for the admin who made the export, once, and
/// for <see cref="Lifetime"/>. The file is encrypted, and deleted when it was downloaded or has expired.
/// </summary>
internal sealed class BackupExports(HomePortOptions options, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);

    public string Add(string path, int userId, string fileName)
    {
        DeleteExpired();
        var ticket = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _tickets[ticket] = new Ticket(path, userId, fileName, time.GetUtcNow().UtcDateTime + Lifetime);
        return ticket;
    }

    /// <summary>The archive for <paramref name="ticket"/>, removed from the list, or null when it isn't this user's or has expired.</summary>
    public (string Path, string FileName)? Take(string ticket, int userId)
    {
        if (!_tickets.TryGetValue(ticket, out var found) || found.UserId != userId || !_tickets.TryRemove(new(ticket, found)))
        {
            return null;
        }

        if (found.Expires <= time.GetUtcNow().UtcDateTime || !File.Exists(found.Path))
        {
            BackupFolders.TryDelete(found.Path);
            return null;
        }

        return (found.Path, found.FileName);
    }

    /// <summary>Deletes expired archives, and archives no ticket names (left by a restart) once they're older than <see cref="Lifetime"/>.</summary>
    public void DeleteExpired()
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var (key, ticket) in _tickets)
        {
            if (ticket.Expires <= now && _tickets.TryRemove(new(key, ticket)))
            {
                BackupFolders.TryDelete(ticket.Path);
            }
        }

        var folder = Path.Combine(options.ResolvedDataPath, BackupFolders.WorkFolderName);
        if (!Directory.Exists(folder))
        {
            return;
        }

        var waiting = _tickets.Values.Select(t => t.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "export-*" + BackupExport.Extension))
        {
            if (!waiting.Contains(file) && File.GetLastWriteTimeUtc(file) < now - Lifetime)
            {
                BackupFolders.TryDelete(file);
            }
        }
    }

    private sealed record Ticket(string Path, int UserId, string FileName, DateTime Expires);
}
