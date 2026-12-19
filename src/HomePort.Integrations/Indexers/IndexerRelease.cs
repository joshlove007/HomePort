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

    /// <summary>
    /// The only query parameters a details link may have: the ones trackers and indexers use to name a torrent or a page.
    /// Anything else (<c>passkey</c>, <c>sid</c>, <c>PHPSESSID</c>, <c>torrent_pass</c>, <c>cookie</c>, or a name nobody
    /// thought of) could be a credential, so a link with one isn't kept at all.
    /// </summary>
    private static readonly HashSet<string> AllowedParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "t", "tid", "torrentid", "torrent_id", "topic", "topicid", "page", "action", "view", "mode", "do", "cat", "category",
    };

    /// <summary>
    /// <paramref name="url"/> when it's an absolute http(s) URL without user info, without path parameters
    /// (<c>;jsessionid=</c>) and whose query only names a torrent or page (<see cref="AllowedParameters"/>); else null.
    /// The fragment is dropped.
    /// </summary>
    public static string? SafeDetails(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlLength ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.UserInfo.Length > 0 || string.IsNullOrEmpty(uri.Host) ||
            Uri.UnescapeDataString(uri.AbsolutePath).Contains(';', StringComparison.Ordinal))
        {
            return null;
        }

        foreach (var pair in uri.Query.TrimStart('?').Split(['&', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(pair.Split('=', 2)[0].Replace('+', ' ')).Trim();
            if (!AllowedParameters.Contains(name))
            {
                return null;
            }
        }

        return uri.GetLeftPart(UriPartial.Query);
    }
}
