using System.Globalization;
using System.Text.Json.Nodes;
using HomePort.Integrations.QBittorrent;

namespace HomePort.Web.Homepage.Widgets.QBittorrent;

/// <summary>
/// The card's JSON: transfer speeds and the torrents the settings let through, formatted for display, at most
/// <see cref="MaxTorrents"/> of them. Only what the card shows goes in, no paths, trackers or hashes.
/// </summary>
internal static class QBittorrentCard
{
    public const int MaxTorrents = 25;

    /// <summary>
    /// The card for a snapshot that was read. One qBittorrent couldn't give (an unexpected or unreadable answer) is
    /// thrown as <see cref="HttpRequestException"/>, so the card shows the usual "couldn't be reached" line (502).
    /// </summary>
    public static object Build(QBittorrentSnapshot queue, QBittorrentSettings settings)
    {
        if (queue.Outcome == QBittorrentOutcome.Failed)
        {
            throw new HttpRequestException("qBittorrent didn't return a readable torrent list.");
        }

        var title = settings.Combine ? "Downloaders" : "qBittorrent";
        if (queue.Outcome != QBittorrentOutcome.Ok)
        {
            return new
            {
                title,
                ok = false,
                failure = HomepageCardFailure.Credentials,
                problem = "qBittorrent didn't accept the username and password.",
                torrents = Array.Empty<object>(),
            };
        }

        var visible = QBittorrentTorrents.Visible(queue.Torrents, settings).Select(QBittorrentTorrent.From).ToList();
        var all = queue.Torrents.OfType<JsonObject>().Select(QBittorrentTorrent.From).ToList();
        var download = Speed(queue.Transfer, "dl_info_speed") ?? QBittorrentTorrent.SaturatingSum(all.Select(t => t.DownloadSpeed));
        var upload = Speed(queue.Transfer, "up_info_speed") ?? QBittorrentTorrent.SaturatingSum(all.Select(t => t.UploadSpeed));
        var hidden = visible.Count - MaxTorrents;
        return new
        {
            title,
            ok = true,
            problem = (string?)null,
            download = Rate(download),
            upload = Rate(upload),
            summary = Summary(all),
            empty = visible.Count == 0,
            more = hidden > 0 ? $"and {hidden} more" : null,
            torrents = visible.Take(MaxTorrents).Select(Row).ToList(),
        };
    }

    private static object Row(QBittorrentTorrent torrent)
    {
        var percent = Math.Clamp(Math.Floor(torrent.Progress * 1000) / 10, 0, 100);
        var kind = Kind(torrent.State);
        return new
        {
            name = torrent.Name,
            state = StateLabel(torrent.State),
            percent,
            percentText = percent.ToString("0.#", CultureInfo.InvariantCulture) + "%",
            down = torrent.DownloadSpeed > 0 ? Rate(torrent.DownloadSpeed) : null,
            up = torrent.UploadSpeed > 0 ? Rate(torrent.UploadSpeed) : null,
            eta = torrent.Progress < 1 && kind == "downloading" ? Eta(torrent.EtaSeconds) : null,
            size = Bytes(torrent.Size),
            ratio = torrent.Ratio.ToString("0.00", CultureInfo.InvariantCulture),
            category = string.IsNullOrEmpty(torrent.Category) ? null : torrent.Category,
            error = kind == "error",
            paused = kind == "paused",
            done = torrent.Progress >= 1,
        };
    }

    private static string Summary(List<QBittorrentTorrent> all)
    {
        var downloading = all.Count(t => Kind(t.State) == "downloading");
        var seeding = all.Count(t => Kind(t.State) == "seeding");
        var torrents = all.Count == 1 ? "1 torrent" : $"{all.Count} torrents";
        return $"{torrents} · {downloading} downloading · {seeding} seeding";
    }

    private static long? Speed(JsonObject? transfer, string field) =>
        transfer?[field] is JsonValue value && value.TryGetValue<long>(out var speed) && speed >= 0 ? speed : null;

    /// <summary>downloading, seeding, paused, queued, checking, error or other, from qBittorrent's torrent state.</summary>
    internal static string Kind(string state) => state switch
    {
        "downloading" or "forcedDL" or "metaDL" or "forcedMetaDL" or "stalledDL" or "allocating" => "downloading",
        "uploading" or "forcedUP" or "stalledUP" => "seeding",
        "pausedDL" or "pausedUP" or "stoppedDL" or "stoppedUP" => "paused",
        "queuedDL" or "queuedUP" => "queued",
        "checkingDL" or "checkingUP" or "checkingResumeData" or "moving" => "checking",
        "error" or "missingFiles" => "error",
        _ => "other",
    };

    internal static string StateLabel(string state) => state switch
    {
        "downloading" or "forcedDL" => "Downloading",
        "metaDL" or "forcedMetaDL" => "Fetching metadata",
        "stalledDL" => "Stalled",
        "allocating" => "Allocating",
        "uploading" or "forcedUP" => "Seeding",
        "stalledUP" => "Seeding (idle)",
        "pausedDL" or "stoppedDL" => "Paused",
        "pausedUP" or "stoppedUP" => "Completed",
        "queuedDL" or "queuedUP" => "Queued",
        "checkingDL" or "checkingUP" or "checkingResumeData" => "Checking",
        "moving" => "Moving",
        "error" => "Error",
        "missingFiles" => "Missing files",
        _ => "Unknown",
    };

    internal static string Rate(long bytesPerSecond) => Bytes(bytesPerSecond) + "/s";

    /// <summary>Binary units, as qBittorrent shows them: 512 B, 1.5 KiB, 2.3 GiB.</summary>
    internal static string Bytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        double value = Math.Max(bytes, 0);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{value.ToString("0", CultureInfo.InvariantCulture)} B"
            : $"{value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    /// <summary>"45s", "12m", "2h 5m", "3d 4h"; "∞" for qBittorrent's "no estimate".</summary>
    internal static string? Eta(long seconds)
    {
        if (seconds <= 0)
        {
            return null;
        }

        if (seconds >= QBittorrentTorrent.InfiniteEta)
        {
            return "∞";
        }

        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalDays >= 1 ? $"{(int)time.TotalDays}d {time.Hours}h"
            : time.TotalHours >= 1 ? $"{time.Hours}h {time.Minutes}m"
            : time.TotalMinutes >= 1 ? $"{time.Minutes}m"
            : $"{time.Seconds}s";
    }
}
