using System.Net;

namespace HomePort.Integrations.Indexers;

/// <summary>
/// One search result from Jackett or Prowlarr, cut down to what the card shows. Nothing here holds the app's API key or
/// a tracker passkey: download links, magnet links and posters (which carry them) are left out, and
/// <see cref="DetailsUrl"/> is only kept when it's a plain http(s) page (<see cref="IndexerLinks.SafeDetails"/>).
/// </summary>
public sealed record IndexerRelease
{
    public required string Title { get; init; }

    /// <summary>The indexer's name as the app shows it.</summary>
    public string? Indexer { get; init; }

    /// <summary>Prowlarr's numeric indexer id; null for Jackett.</summary>
    public int? IndexerId { get; init; }

    public string? Category { get; init; }

    public long? Size { get; init; }

    public int? Seeders { get; init; }

    /// <summary>Leechers (Prowlarr) or peers (Jackett).</summary>
    public int? Peers { get; init; }

    public int? Grabs { get; init; }

    public DateTime? Published { get; init; }

    /// <summary><c>torrent</c> or <c>usenet</c> when the app says.</summary>
    public string? Protocol { get; init; }

    public string? DetailsUrl { get; init; }

    /// <summary>
    /// Jackett: the result's blackhole link relative to Jackett's base URL, without the API key
    /// (<c>bh/&lt;indexer&gt;/?path=...&amp;file=...</c>); null when Jackett has no blackhole folder set.
    /// </summary>
    public string? BlackholeLink { get; init; }

    /// <summary>
    /// Prowlarr: the release's <c>guid</c>, which a grab names it by. It can be the tracker's download URL with a passkey in
    /// it, so it stays on the server.
    /// </summary>
    public string? ReleaseId { get; init; }
}

/// <summary>What a search answered: the status and, for a readable 2xx answer, the releases (at most a few hundred).</summary>
/// <param name="Indexers">How many indexers were asked, when the app says (Jackett).</param>
/// <param name="FailedIndexers">How many of them failed.</param>
public sealed record IndexerSearchAnswer(HttpStatusCode Status, IReadOnlyList<IndexerRelease>? Releases, int? Indexers = null, int? FailedIndexers = null);

/// <summary>Links from search results that may go to a browser.</summary>
public static class IndexerLinks
{
    public const int MaxUrlLength = 2000;

    private static readonly string[] SecretWords = ["key", "pass", "token", "auth", "secret", "sid", "rss", "uid", "hash", "sig"];

    /// <summary>
    /// <paramref name="url"/> when it's an absolute http(s) URL without user info and without a query parameter that
    /// could be a credential (<c>apikey</c>, <c>passkey</c>, <c>torrent_pass</c>, <c>authkey</c>...); else null.
    /// </summary>
    public static string? SafeDetails(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlLength ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length > 0 || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(pair.Split('=', 2)[0].Replace('+', ' '));
            if (SecretWords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }
        }

        return uri.AbsoluteUri;
    }
}
