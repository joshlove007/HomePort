using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace HomePort.Integrations.QBittorrent;

public enum QBittorrentOutcome
{
    /// <summary>Signed in and got the torrent list.</summary>
    Ok,

    /// <summary>qBittorrent gave no session cookie: wrong username or password, or it banned HomePort's address.</summary>
    NoSession,

    /// <summary>Signed in, but the torrent list call failed or didn't return a JSON array.</summary>
    Failed,
}

/// <summary>
/// The torrent list as qBittorrent returned it (sorted by qBittorrent, not filtered) and the global transfer info, which
/// is null when that call failed.
/// </summary>
public sealed record QBittorrentSnapshot(QBittorrentOutcome Outcome, JsonArray Torrents, JsonObject? Transfer)
{
    public static QBittorrentSnapshot NoSession { get; } = new(QBittorrentOutcome.NoSession, [], null);

    public static QBittorrentSnapshot Failed { get; } = new(QBittorrentOutcome.Failed, [], null);
}

/// <summary>
/// Keeps qBittorrent's session cookie in memory (one session: HomePort talks to one qBittorrent) and signs in again
/// when qBittorrent answers 403, which is how it says the session expired. A refused login is remembered for
/// <see cref="RefusedLoginPause"/>, so a wrong password isn't tried again on every card refresh; qBittorrent bans an
/// address after a few failures. Both are keyed by a hash of the connection and the credentials, so changing the
/// settings starts over at once. Registered as a singleton.
/// </summary>
public sealed class QBittorrentSessions(TimeProvider time) : IDisposable
{
    public static readonly TimeSpan RefusedLoginPause = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _login = new(1, 1);
    private volatile Entry? _session;
    private volatile Entry? _refused;

    private sealed record Entry(string Key, string Value, DateTimeOffset Until);

    public void Dispose() => _login.Dispose();

    /// <summary>
    /// Signs in if needed and reads the torrent list and transfer info. Transport errors (unreachable, timeout) are
    /// thrown as <see cref="HttpRequestException"/> or <see cref="TaskCanceledException"/>.
    /// </summary>
    public async Task<QBittorrentSnapshot> LoadQueueAsync(QBittorrentClient client, QBittorrentSettings settings, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(settings);
        var currentApi = settings.UsesCurrentApi();
        var key = Key(settings, password);
        var sort = string.IsNullOrWhiteSpace(settings.SortOrder) ? "eta" : settings.SortOrder.Trim();

        if (await CookieAsync(client, settings, password, key, stale: null, cancellationToken) is not { } cookie)
        {
            return QBittorrentSnapshot.NoSession;
        }

        var torrents = await client.GetTorrentsAsync(currentApi, cookie, sort, settings.ReverseSorting, cancellationToken);
        if (torrents.Status == HttpStatusCode.Forbidden)
        {
            if (await CookieAsync(client, settings, password, key, stale: cookie, cancellationToken) is not { } fresh)
            {
                return QBittorrentSnapshot.NoSession;
            }

            cookie = fresh;
            torrents = await client.GetTorrentsAsync(currentApi, cookie, sort, settings.ReverseSorting, cancellationToken);
        }

        if (torrents.Value is null)
        {
            return QBittorrentSnapshot.Failed;
        }

        var transfer = await client.GetTransferInfoAsync(currentApi, cookie, cancellationToken);
        return new QBittorrentSnapshot(QBittorrentOutcome.Ok, torrents.Value, transfer.Value);
    }

    /// <summary>The session cookie for <paramref name="key"/>, signing in when there is none or it's <paramref name="stale"/>.</summary>
    private async Task<string?> CookieAsync(
        QBittorrentClient client, QBittorrentSettings settings, string? password, string key, string? stale, CancellationToken cancellationToken)
    {
        if (_session is { } known && known.Key == key && known.Value != stale)
        {
            return known.Value;
        }

        await _login.WaitAsync(cancellationToken);
        try
        {
            // Another request may have signed in while this one waited.
            if (_session is { } current && current.Key == key && current.Value != stale)
            {
                return current.Value;
            }

            var now = time.GetUtcNow();
            if (_refused is { } refused && refused.Key == key && now < refused.Until)
            {
                return null;
            }

            _session = null;
            var cookie = await client.LoginAsync(settings.UsesCurrentApi(), settings.Username ?? string.Empty, password ?? string.Empty, cancellationToken);
            if (cookie is null)
            {
                // From when the refusal arrived: a slow login mustn't use up part of the pause.
                _refused = new Entry(key, string.Empty, time.GetUtcNow() + RefusedLoginPause);
                return null;
            }

            _refused = null;
            _session = new Entry(key, cookie, DateTimeOffset.MaxValue);
            return cookie;
        }
        finally
        {
            _login.Release();
        }
    }

    /// <summary>Changes whenever anything that decides where and how HomePort signs in changes. Kept in memory only.</summary>
    internal static string Key(QBittorrentSettings settings, string? password)
    {
        var server = settings.Server();
        var text = string.Join('\n',
            server?.BaseUri.ToString() ?? string.Empty,
            settings.UsesCurrentApi() ? QBittorrentSettings.CurrentApi : QBittorrentSettings.LegacyApi,
            settings.DisableCertCheck ? "1" : "0",
            settings.UseCustomCertificate ? "1" : "0",
            settings.Username ?? string.Empty,
            password ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
