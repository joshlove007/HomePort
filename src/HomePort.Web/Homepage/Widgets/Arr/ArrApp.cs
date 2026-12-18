using HomePort.Integrations.Arr;

namespace HomePort.Web.Homepage.Widgets.Arr;

/// <summary>
/// One of the *arr apps and the names it goes by: its widgets (<see cref="CalendarType"/>, the upcoming card that the
/// Organizr item <c>homepage&lt;App&gt;Enabled</c> switches; <see cref="QueueType"/>, the download queue), its settings
/// section and secret, and the Organizr keys its routes report as missing.
/// </summary>
public sealed record ArrApp(string Id, string Name, ArrKind Kind, string UrlKey, string TokenKey, string Items)
{
    public static readonly ArrApp Sonarr = new("sonarr", "Sonarr", ArrKind.Sonarr, "sonarrURL", "sonarrToken", "episodes");

    public static readonly ArrApp Radarr = new("radarr", "Radarr", ArrKind.Radarr, "radarrURL", "radarrToken", "movies");

    public static readonly ArrApp Lidarr = new("lidarr", "Lidarr", ArrKind.Lidarr, "lidarrURL", "lidarrToken", "albums");

    public static IReadOnlyList<ArrApp> All { get; } = [Sonarr, Radarr, Lidarr];

    /// <summary>The upcoming card's widget type, which is also the gate of <c>/api/v2/homepage/&lt;app&gt;/calendar</c>.</summary>
    public string CalendarType => Id;

    /// <summary>The queue card's widget type, the gate of <c>/api/v2/homepage/&lt;app&gt;/queue</c>.</summary>
    public string QueueType => Id + "queue";

    public string Section => $"homepage.{Id}";

    public string TokenSecret => $"homepage.{Id}.token";

    /// <summary>The integration client's name.</summary>
    public string ClientName => Id;

    public string SettingsPage => $"/admin/homepage/{Id}";

    /// <summary>Organizr has an "unmonitored" switch for Sonarr and Radarr only.</summary>
    public bool HasUnmonitored => Kind != ArrKind.Lidarr;

    public bool HasReleaseTypes => Kind == ArrKind.Radarr;
}
