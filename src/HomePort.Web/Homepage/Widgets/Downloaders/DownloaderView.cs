using System.Globalization;
using HomePort.Integrations.Deluge;
using HomePort.Integrations.Downloaders;
using HomePort.Web.Homepage.Widgets.QBittorrent;

namespace HomePort.Web.Homepage.Widgets.Downloaders;

/// <summary>
/// A download client card's JSON: speeds, the queue entries the settings let through (at most <see cref="MaxItems"/>),
/// the latest finished jobs where the app keeps a history, and the pause/resume buttons for those who may use them.
/// Only what the card shows goes in, formatted the way the qBittorrent card formats it.
/// </summary>
internal static class DownloaderView
{
    public const int MaxItems = QBittorrentCard.MaxTorrents;

    public const int MaxHistory = 5;

    /// <summary>
    /// The card for a snapshot. One the app couldn't give (an unexpected or unreadable answer) is thrown as
    /// <see cref="HttpRequestException"/>, so the card shows the usual "couldn't be reached" line (502).
    /// </summary>
    public static object Build(DownloaderApp app, DownloaderSnapshot snapshot, DownloaderSettings settings, bool canControl)
    {
        if (snapshot.Outcome == DownloaderOutcome.Failed)
        {
            throw new HttpRequestException($"{app.Title} didn't return a readable queue.");
        }

        var title = settings.Combine ? "Downloaders" : app.Title;
        if (snapshot.Outcome != DownloaderOutcome.Ok)
        {
            return new
            {
                title,
                ok = false,
                failure = snapshot.Outcome == DownloaderOutcome.Disconnected ? HomepageCardFailure.Unavailable : HomepageCardFailure.Credentials,
                problem = Problem(app, snapshot.Outcome),
                items = Array.Empty<object>(),
                history = Array.Empty<object>(),
            };
        }

        var (hideSeeding, hideCompleted) = settings is TorrentClientSettings torrent ? (torrent.HideSeeding, torrent.HideCompleted) : (false, false);
        var hideState = settings is DelugeSettings { HideStatus: true };
        var visible = snapshot.Visible(hideSeeding, hideCompleted);
        var hidden = visible.Count - MaxItems;
        var control = canControl && app.CanPause && snapshot.Paused is not null;
        return new
        {
            title,
            ok = true,
            problem = (string?)null,
            download = snapshot.DownloadSpeed is { } down ? QBittorrentCard.Rate(down) : null,
            upload = snapshot.UploadSpeed is { } up ? QBittorrentCard.Rate(up) : null,
            paused = snapshot.Paused == true,
            summary = Summary(app, snapshot.Queue),
            empty = visible.Count == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
            items = visible.Take(MaxItems).Select(item => Row(item, hideState)).ToList(),
            history = (snapshot.History ?? []).Take(MaxHistory).Select(History).ToList(),
            canPause = control && snapshot.Paused == false,
            canResume = control && snapshot.Paused == true,
        };
    }

    internal static string Problem(DownloaderApp app, DownloaderOutcome outcome) => outcome == DownloaderOutcome.Disconnected
        ? $"{app.Title}'s web UI isn't connected to a {app.Title} daemon. Connect it in its Connection Manager."
        : $"{app.Title} didn't accept the {app.Credentials}.";

    private static object Row(DownloadItem item, bool hideState)
    {
        var percent = Math.Clamp(Math.Floor(item.Progress * 1000) / 10, 0, 100);
        return new
        {
            name = item.Name,
            state = hideState ? null : item.State,
            percent,
            percentText = percent.ToString("0.#", CultureInfo.InvariantCulture) + "%",
            down = item.DownloadSpeed > 0 ? QBittorrentCard.Rate(item.DownloadSpeed) : null,
            up = item.UploadSpeed > 0 ? QBittorrentCard.Rate(item.UploadSpeed) : null,
            eta = item.EtaSeconds is { } eta ? QBittorrentCard.Eta(eta) : null,
            size = item.Size > 0 ? QBittorrentCard.Bytes(item.Size) : null,
            ratio = item.Ratio?.ToString("0.00", CultureInfo.InvariantCulture),
            category = string.IsNullOrEmpty(item.Category) ? null : item.Category,
            error = item.Kind == DownloadKind.Error,
            paused = item.Kind is DownloadKind.Paused or DownloadKind.Done,
            done = item.Progress >= 1,
        };
    }

    private static object History(DownloadHistoryItem item) => new
    {
        name = item.Name,
        state = item.State,
        failed = item.Failed,
        size = item.Size > 0 ? QBittorrentCard.Bytes(item.Size) : null,
        completed = item.Completed?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        category = string.IsNullOrEmpty(item.Category) ? null : item.Category,
    };

    private static string Summary(DownloaderApp app, IReadOnlyList<DownloadItem> all)
    {
        var downloading = all.Count(item => item.Kind == DownloadKind.Downloading);
        var seeding = all.Count(item => item.Kind == DownloadKind.Seeding);
        var count = all.Count == 1 ? $"1 {app.ItemNoun}" : $"{all.Count} {app.ItemNoun}s";
        return seeding > 0 ? $"{count} · {downloading} downloading · {seeding} seeding" : $"{count} · {downloading} downloading";
    }
}
