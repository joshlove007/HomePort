using System.Text.Json.Nodes;

namespace HomePort.Integrations.Downloaders;

/// <summary>What a download is doing, across the apps' own state names.</summary>
public enum DownloadKind
{
    Downloading,
    Seeding,
    Paused,
    Queued,
    Checking,
    Error,

    /// <summary>Finished and stopped (qBittorrent's <c>pausedUP</c>): what "hide completed" leaves out.</summary>
    Done,
    Other,
}

/// <summary>
/// One entry of a download queue, read from the app's own object. <see cref="Upstream"/> is a copy of that object with
/// only the fields HomePort passes on (never paths, passwords, tracker or indexer URLs), for the Organizr-compatible routes.
/// </summary>
public sealed record DownloadItem(
    JsonObject Upstream,
    string Name,
    DownloadKind Kind,
    string State,
    double Progress,
    long DownloadSpeed,
    long UploadSpeed,
    long? EtaSeconds,
    long Size,
    double? Ratio,
    string Category);

/// <summary>A finished job from the app's history; <see cref="Upstream"/> as for <see cref="DownloadItem"/>.</summary>
public sealed record DownloadHistoryItem(JsonObject Upstream, string Name, string State, bool Failed, long Size, DateTimeOffset? Completed, string Category);

public enum DownloaderOutcome
{
    /// <summary>Got the queue.</summary>
    Ok,

    /// <summary>The app didn't accept the credentials (or refused them a moment ago, see <see cref="DownloaderSessions"/>).</summary>
    Refused,

    /// <summary>The app answered, but not with something HomePort could read.</summary>
    Failed,

    /// <summary>Deluge only: its web UI isn't connected to a Deluge daemon.</summary>
    Disconnected,
}

/// <summary>
/// A download client's queue as the app returned it (in its order, not filtered), its history where the app keeps one
/// (null otherwise), the overall speeds in bytes/s when known, and whether the whole queue is paused (SABnzbd, NZBGet).
/// <paramref name="Status"/> is the app's own overall state for the Organizr-compatible route, checked and in the app's
/// order (JDownloader's downloader state, whether LinkGrabber is collecting, whether an update is ready), or null.
/// </summary>
public sealed record DownloaderSnapshot(
    DownloaderOutcome Outcome,
    IReadOnlyList<DownloadItem> Queue,
    IReadOnlyList<DownloadHistoryItem>? History = null,
    long? DownloadSpeed = null,
    long? UploadSpeed = null,
    bool? Paused = null,
    JsonArray? Status = null)
{
    public static DownloaderSnapshot Refused { get; } = new(DownloaderOutcome.Refused, []);

    public static DownloaderSnapshot Failed { get; } = new(DownloaderOutcome.Failed, []);

    public static DownloaderSnapshot Disconnected { get; } = new(DownloaderOutcome.Disconnected, []);

    /// <summary>
    /// The queue entries the settings let through: seeding ones leave with <paramref name="hideSeeding"/>, finished and
    /// stopped ones with <paramref name="hideCompleted"/>.
    /// </summary>
    public IReadOnlyList<DownloadItem> Visible(bool hideSeeding, bool hideCompleted) =>
        [.. Queue.Where(item => !(hideSeeding && item.Kind == DownloadKind.Seeding) && !(hideCompleted && item.Kind == DownloadKind.Done))];
}
