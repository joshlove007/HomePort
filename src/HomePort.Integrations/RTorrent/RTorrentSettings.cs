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

    public const int MaxLimit = 10_000;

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
    ];

    public string Username { get; set; } = string.Empty;

    /// <summary>The full XML-RPC address, when it isn't <c>&lt;Url&gt;/RPC2</c>; used instead of <see cref="DownloaderSettings.Url"/>.</summary>
    public string UrlOverride { get; set; } = string.Empty;

    public string SortOrder { get; set; } = DefaultSortOrder;

    public bool ReverseSorting { get; set; }

    /// <summary>Torrents with this label (ruTorrent's, in <c>d.custom1</c>) are left out.</summary>
    public string IgnoreLabel { get; set; } = string.Empty;

    /// <summary>The most torrents listed; 0 or less lists them all.</summary>
    public int Limit { get; set; } = 200;

    /// <summary>Whether the XML-RPC address is <see cref="UrlOverride"/> rather than the URL plus <c>RPC2</c>.</summary>
    public bool HasOverride() => !string.IsNullOrWhiteSpace(UrlOverride);

    /// <summary>Where the XML-RPC calls go, and so where the credentials go: the override when there is one.</summary>
    public override IntegrationServer? Server() => IntegrationServer.Create(HasOverride() ? UrlOverride : Url, DisableCertCheck, UseCustomCertificate);

    public override bool HasAddress() => base.HasAddress() || HasOverride();

    public override int? ListLimit() => Limit > 0 ? Limit : null;
}
