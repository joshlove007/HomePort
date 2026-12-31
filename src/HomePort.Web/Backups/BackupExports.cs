using System.Collections.Concurrent;
using System.Security.Cryptography;
using HomePort.Web.Hosting;

namespace HomePort.Web.Backups;

/// <summary>
/// Export archives and database backups waiting to be downloaded. The page makes the ticket, then the browser fetches the
/// file once from <c>/api/backups/exports/{ticket}</c>: the ticket is random, only works for the admin who asked for it, once,
/// and for <see cref="Lifetime"/>. An export is encrypted, and deleted when it was downloaded or has expired; a backup stays.
/// </summary>
internal sealed class BackupExports(HomePortOptions options, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);

    /// <param name="keep">For a backup in the backups folder: the file is never deleted here.</param>
    public string Add(string path, int userId, string fileName, bool keep = false)
    {
        DeleteExpired();
        var ticket = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _tickets[ticket] = new Ticket(path, userId, fileName, time.GetUtcNow().UtcDateTime + Lifetime, keep);
        return ticket;
    }

    /// <summary>The file for <paramref name="ticket"/>, removed from the list, or null when it isn't this user's or has expired.</summary>
    public (string Path, string FileName, bool Keep)? Take(string ticket, int userId)
    {
        if (!_tickets.TryGetValue(ticket, out var found) || found.UserId != userId || !_tickets.TryRemove(new(ticket, found)))
        {
            return null;
        }

        if (found.Expires <= time.GetUtcNow().UtcDateTime || !File.Exists(found.Path))
        {
            Discard(found);
            return null;
        }

        return (found.Path, found.FileName, found.Keep);
    }

    /// <summary>Deletes expired archives, and archives no ticket names (left by a restart) once they're older than <see cref="Lifetime"/>.</summary>
    public void DeleteExpired()
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var (key, ticket) in _tickets)
        {
            if (ticket.Expires <= now && _tickets.TryRemove(new(key, ticket)))
            {
                Discard(ticket);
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

    private static void Discard(Ticket ticket)
    {
        if (!ticket.Keep)
        {
            BackupFolders.TryDelete(ticket.Path);
        }
    }

    private sealed record Ticket(string Path, int UserId, string FileName, DateTime Expires, bool Keep);
}
