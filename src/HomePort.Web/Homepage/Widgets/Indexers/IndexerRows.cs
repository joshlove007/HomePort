using HomePort.Integrations;
using HomePort.Integrations.Indexers;
using HomePort.Web.Admin.Overview;

namespace HomePort.Web.Homepage.Widgets.Indexers;

/// <summary>Search results as the card's script and the compat routes show them. Nothing here can hold an API key or a passkey.</summary>
internal static class IndexerRows
{
    /// <summary>The most results a card shows, best seeded first (Jackett and Prowlarr can return hundreds).</summary>
    public const int MaxCardResults = 50;

    /// <summary>
    /// The card's results: title, indexer, category, size, seeders and peers, age, a details link (http(s) and without a
    /// credential, else none) and, for those who may send results on, the key to send it with.
    /// </summary>
    public static List<object> Card(
        IServiceProvider services, IndexerApp app, IntegrationServer server, string apiKey, IReadOnlyList<IndexerRelease> releases, bool canSend, DateTime now) =>
        [.. Ranked(releases).Take(MaxCardResults).Select(release =>
        {
            var meta = new List<string>();
            if (release.Size is { } size)
            {
                meta.Add(HumanText.Size(size));
            }

            if (release.Seeders is { } seeders)
            {
                meta.Add(release.Peers is { } peers ? $"{seeders} seeders · {peers} peers" : $"{seeders} seeders");
            }

            if (release.Published is { } published)
            {
                meta.Add(published > now ? "just now" : HumanText.Ago(published, now));
            }

            return (object)new
            {
                title = release.Title,
                indexer = release.Indexer,
                category = release.Category,
                meta = string.Join(" · ", meta),
                usenet = release.Protocol == "usenet",
                details = release.DetailsUrl,
                send = canSend ? IndexerSource.SendKey(services, app, server, apiKey, release) : null,
            };
        })];

    /// <summary>
    /// Jackett's compat search data: <c>{"Results": [...]}</c> with Jackett's own field names, cut down. <c>BlackholeLink</c>
    /// is relative to Jackett's base URL and has no API key; <c>Link</c>, <c>MagnetUri</c>, <c>Guid</c> and <c>Poster</c> are
    /// left out (they carry the API key or a tracker passkey).
    /// </summary>
    public static object JackettCompat(IReadOnlyList<IndexerRelease> releases, bool canSend) => new
    {
        Results = releases.Select(release => new
        {
            release.Title,
            Tracker = release.Indexer,
            CategoryDesc = release.Category,
            release.Size,
            release.Seeders,
            release.Peers,
            release.Grabs,
            PublishDate = release.Published,
            Details = release.DetailsUrl,
            BlackholeLink = canSend ? release.BlackholeLink : null,
        }).ToList(),
    };

    /// <summary>
    /// Prowlarr's compat search data: a list of releases with Prowlarr's own field names, cut down. The release's guid is
    /// replaced by <c>token</c> (for <c>POST /homepage/prowlarr/download/</c>, null unless the caller may send results on);
    /// <c>downloadUrl</c> and <c>magnetUrl</c> are left out.
    /// </summary>
    public static List<object> ProwlarrCompat(
        IServiceProvider services, IntegrationServer server, string apiKey, IReadOnlyList<IndexerRelease> releases, bool canSend) =>
        [.. releases.Select(release => (object)new
        {
            title = release.Title,
            indexer = release.Indexer,
            indexerId = release.IndexerId,
            categories = release.Category is null ? [] : new[] { new { name = release.Category } },
            size = release.Size,
            seeders = release.Seeders,
            leechers = release.Peers,
            grabs = release.Grabs,
            publishDate = release.Published,
            protocol = release.Protocol,
            infoUrl = release.DetailsUrl,
            token = canSend ? IndexerSource.SendKey(services, IndexerApp.Prowlarr, server, apiKey, release) : null,
        })];

    /// <summary>Most seeders first (usenet results have none), then newest.</summary>
    private static IEnumerable<IndexerRelease> Ranked(IReadOnlyList<IndexerRelease> releases) =>
        releases.OrderByDescending(r => r.Seeders ?? -1).ThenByDescending(r => r.Published ?? DateTime.MinValue);
}
