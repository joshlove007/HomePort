using System.Text.Json.Nodes;

namespace HomePort.Integrations.QBittorrent;

/// <summary>The fields of a qBittorrent torrent object that HomePort shows. Missing or odd values read as 0 / empty.</summary>
public sealed record QBittorrentTorrent(
    string Name, string State, double Progress, long DownloadSpeed, long UploadSpeed, long EtaSeconds, long Size, double Ratio, string Category)
{
    /// <summary>qBittorrent's ETA for "no estimate" (100 days).</summary>
    public const long InfiniteEta = 8_640_000;

    public static QBittorrentTorrent From(JsonObject torrent) => new(
        Text(torrent, "name"),
        Text(torrent, "state"),
        Number(torrent, "progress"),
        (long)Number(torrent, "dlspeed"),
        (long)Number(torrent, "upspeed"),
        (long)Number(torrent, "eta"),
        (long)Number(torrent, "size"),
        Number(torrent, "ratio"),
        Text(torrent, "category"));

    internal static string Text(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;

    internal static double Number(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : 0;
}

/// <summary>Which torrents the widget shows, by qBittorrent's torrent states.</summary>
public static class QBittorrentTorrents
{
    /// <summary>Seeding states hidden by <see cref="QBittorrentSettings.HideSeeding"/> (docs/spec/api/homepage.md).</summary>
    public static readonly IReadOnlySet<string> SeedingStates = new HashSet<string>(StringComparer.Ordinal) { "uploading", "stalledUP", "queuedUP" };

    /// <summary>
    /// Finished, paused torrents hidden by <see cref="QBittorrentSettings.HideCompleted"/>: <c>pausedUP</c>, which
    /// qBittorrent 5 renamed <c>stoppedUP</c>.
    /// </summary>
    public static readonly IReadOnlySet<string> CompletedStates = new HashSet<string>(StringComparer.Ordinal) { "pausedUP", "stoppedUP" };

    /// <summary>
    /// Fields left out of what HomePort passes on: the tracker URL and magnet link carry private trackers' passkeys,
    /// which are credentials.
    /// </summary>
    public static readonly IReadOnlyList<string> PrivateFields = ["tracker", "magnet_uri"];

    /// <summary>The torrents the settings let through, in qBittorrent's order, as copies without <see cref="PrivateFields"/>.</summary>
    public static List<JsonObject> Visible(JsonArray torrents, QBittorrentSettings settings)
    {
        ArgumentNullException.ThrowIfNull(torrents);
        ArgumentNullException.ThrowIfNull(settings);
        var visible = new List<JsonObject>();
        foreach (var torrent in torrents.OfType<JsonObject>())
        {
            var state = QBittorrentTorrent.Text(torrent, "state");
            if ((settings.HideSeeding && SeedingStates.Contains(state)) || (settings.HideCompleted && CompletedStates.Contains(state)))
            {
                continue;
            }

            var copy = (JsonObject)torrent.DeepClone();
            foreach (var field in PrivateFields)
            {
                copy.Remove(field);
            }

            visible.Add(copy);
        }

        return visible;
    }
}
