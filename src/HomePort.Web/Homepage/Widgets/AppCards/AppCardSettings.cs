using HomePort.Integrations;

namespace HomePort.Web.Homepage.Widgets.AppCards;

/// <summary>
/// The settings of one of the simple app cards (Home Assistant, Immich, Nextcloud, RSS, Vaultwarden), each in its own
/// section, <c>homepage.&lt;type&gt;</c>. A token or API key is a secret (<see cref="AppCardApp.SecretName"/>), never
/// stored here. <see cref="Entities"/> and <see cref="Limit"/> are only used by the cards that offer them.
/// </summary>
internal sealed class AppCardSettings
{
    /// <summary>The address HomePort's server reads (for RSS, the feed itself).</summary>
    public string Url { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    /// <summary>The card's title; empty shows the app's name.</summary>
    public string Header { get; set; } = string.Empty;

    public bool HeaderToggle { get; set; } = true;

    /// <summary>An "Open" link under the card, to <see cref="LinkUrl"/> or, without one, to the URL.</summary>
    public bool ShowLink { get; set; } = true;

    /// <summary>Where people open the app in their browser, when that isn't the address HomePort reads.</summary>
    public string LinkUrl { get; set; } = string.Empty;

    /// <summary>Home Assistant: the entities to show, by id, separated by commas or new lines.</summary>
    public string Entities { get; set; } = string.Empty;

    /// <summary>RSS: how many entries to show.</summary>
    public int Limit { get; set; } = 5;

    public int RefreshMs { get; set; } = 300_000;

    /// <summary>The ids in <see cref="Entities"/>, in order, each once.</summary>
    public IReadOnlyList<string> EntityIds() =>
        [.. Entities.Split([',', '\n', '\r', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];

    /// <summary>A link for people's browsers as typed (path, query and fragment kept): whole http(s) addresses only, no user name.</summary>
    public static string? BrowserLink(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        uri.Host.Length > 0 && uri.UserInfo.Length == 0
            ? uri.AbsoluteUri
            : null;

    /// <summary>Where the app is; null when the URL is empty or not a usable http(s) address.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}
