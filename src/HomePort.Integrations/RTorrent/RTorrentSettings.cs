using HomePort.Integrations.Downloaders;

namespace HomePort.Integrations.RTorrent;

/// <summary>
/// The rTorrent widget's settings, section <c>homepage.rtorrent</c> (names and defaults are the importer's contract in
/// docs/import.md). The XML-RPC password is a secret, <see cref="PasswordSecret"/>, never stored here.
/// </summary>
public sealed class RTorrentSettings : TorrentClientSettings
{
    public const string Section = "homepage.rtorrent";

    public const string PasswordSecret = "homepage.rtorrent.password";

    public const string DefaultSortOrder = "datea";

    /// <summary>What a <see cref="Limit"/> of 0 (or less) lists, as in Organizr.</summary>
    public const int UnsetLimit = 1000;

    public const int MaxUrlLength = 2000;

    /// <summary>The sort orders offered: a field and <c>a</c> (ascending) or <c>d</c> (descending).</summary>
    public static readonly IReadOnlyList<(string Value, string Label)> SortOrders =
    [
        ("datea", "Oldest first"),
        ("dated", "Newest first"),
        ("namea", "Name, A to Z"),
        ("named", "Name, Z to A"),
        ("sizea", "Smallest first"),
        ("sized", "Largest first"),
        ("progressa", "Least done first"),
        ("progressd", "Most done first"),
        ("ratioa", "Lowest ratio first"),
        ("ratiod", "Highest ratio first"),
        ("statusa", "Status, A to Z"),
        ("statusd", "Status, Z to A"),
        ("labela", "Label, A to Z"),
        ("labeld", "Label, Z to A"),
        ("hasha", "Hash, A to Z"),
        ("hashd", "Hash, Z to A"),
    ];

    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// The full XML-RPC address (path and query kept as typed), when it isn't <c>&lt;Url&gt;/RPC2</c>; used instead of
    /// <see cref="DownloaderSettings.Url"/>.
    /// </summary>
    public string UrlOverride { get; set; } = string.Empty;

    public string SortOrder { get; set; } = DefaultSortOrder;

    public bool ReverseSorting { get; set; }

    /// <summary>Torrents with one of these labels (comma separated; ruTorrent's, in <c>d.custom1</c>) are left out.</summary>
    public string IgnoreLabel { get; set; } = string.Empty;

    /// <summary>The most torrents listed; 0 (or less) lists up to <see cref="UnsetLimit"/>.</summary>
    public int Limit { get; set; } = 200;

    /// <summary>Whether the XML-RPC address is <see cref="UrlOverride"/> rather than the URL plus <c>RPC2</c>.</summary>
    public bool HasOverride() => !string.IsNullOrWhiteSpace(UrlOverride);

    /// <summary>The address the XML-RPC calls (and so the credentials) go to, or null when it isn't usable.</summary>
    public Uri? Endpoint() => EndpointFor(Url, UrlOverride);

    /// <summary>
    /// The XML-RPC address for a URL and an override: the override exactly as typed (a scheme added when missing), else
    /// the URL plus <c>RPC2</c>, or the URL itself when it already ends in <c>/RPC2</c>. Null when it isn't usable.
    /// </summary>
    public static Uri? EndpointFor(string? url, string? urlOverride)
    {
        if (!string.IsNullOrWhiteSpace(urlOverride))
        {
            return ParseEndpoint(urlOverride);
        }

        if (!IntegrationServer.TryNormalize(url, out var baseUri))
        {
            return null;
        }

        return baseUri.AbsolutePath.EndsWith("/RPC2/", StringComparison.OrdinalIgnoreCase)
            ? new Uri(baseUri.AbsoluteUri[..^1])
            : new Uri(baseUri, "RPC2");
    }

    /// <summary>A full http(s) endpoint: path, trailing slash and query kept; no fragment, no user info.</summary>
    public static Uri? ParseEndpoint(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length is 0 or > MaxUrlLength || trimmed.Any(char.IsWhiteSpace))
        {
            return null;
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : null;
    }

    /// <summary>
    /// The server the client is made for: its scheme, host and port (the request goes to <see cref="Endpoint"/>, which
    /// may carry a query a base URL can't).
    /// </summary>
    public override IntegrationServer? Server() =>
        Endpoint() is { } endpoint ? IntegrationServer.Create(endpoint.GetLeftPart(UriPartial.Authority), DisableCertCheck, UseCustomCertificate) : null;

    public override bool HasAddress() => base.HasAddress() || HasOverride();

    public override string CredentialTarget() => Endpoint()?.AbsoluteUri ?? (HasOverride() ? UrlOverride : Url ?? string.Empty).Trim();

    public override int? ListLimit() => Limit > 0 ? Limit : UnsetLimit;

    /// <summary>The labels to leave out: <see cref="IgnoreLabel"/> split at commas, URL-decoded, trimmed.</summary>
    public IReadOnlyList<string> IgnoredLabels() =>
        [.. (IgnoreLabel ?? string.Empty).Split(',').Select(label => Uri.UnescapeDataString(label).Trim()).Where(label => label.Length > 0)];
}
