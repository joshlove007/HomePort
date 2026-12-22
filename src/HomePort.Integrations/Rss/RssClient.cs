using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;

namespace HomePort.Integrations.Rss;

/// <summary>One entry of a feed: its title, its link (http or https only, else null) and when it was published, if it says.</summary>
public sealed record RssItem(string Title, string? Link, DateTimeOffset? Published);

/// <summary>What the feed's server answered: the status, and the feed's title and newest entries when it was a readable feed.</summary>
public sealed record RssAnswer(HttpStatusCode Status, string? Title, IReadOnlyList<RssItem>? Items);

/// <summary>
/// Reads an RSS 2.0, RSS 1.0 (RDF) or Atom feed. The XML is read without a DTD or any outside entity, and the body is
/// capped, so a feed can't make HomePort fetch anything else or use much memory.
/// </summary>
public sealed class RssClient(HttpClient http)
{
    public const int MaxResponseBytes = 2 * 1024 * 1024;

    public const int MaxItems = 20;

    private const int MaxTitleLength = 300;

    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    /// <summary>
    /// The feed at <paramref name="target"/> (a path and query relative to the server). Throws
    /// <see cref="HttpRequestException"/> when it can't be reached and <see cref="OperationCanceledException"/> when it
    /// doesn't answer in time.
    /// </summary>
    public async Task<RssAnswer> GetAsync(string target, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, target);
        request.Headers.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.9");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        var feed = answer.Body is null ? null : Parse(answer.Body, http.BaseAddress is { } site ? new Uri(site, target) : null);
        return new RssAnswer(answer.Status, feed?.Title, feed?.Items);
    }

    /// <summary>
    /// The feed's title and first <see cref="MaxItems"/> entries; null when the body isn't a feed. A relative link is read
    /// against <paramref name="feedUri"/>, the feed's own address.
    /// </summary>
    internal static (string? Title, IReadOnlyList<RssItem> Items)? Parse(byte[] body, Uri? feedUri = null)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(body);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        var root = document.Root;
        if (root is null)
        {
            return null;
        }

        if (root.Name == Atom + "feed")
        {
            var entries = root.Elements(Atom + "entry").Take(MaxItems).Select(entry => new RssItem(
                Clip(entry.Element(Atom + "title")?.Value),
                Link(AtomLink(entry), feedUri),
                Date(entry.Element(Atom + "published")?.Value ?? entry.Element(Atom + "updated")?.Value)));
            return (Clip(root.Element(Atom + "title")?.Value), [.. entries]);
        }

        // RSS 2.0 keeps its items in <channel>; RSS 1.0 (RDF) beside it. Either way they're named "item" in the root's
        // or the channel's namespace.
        var channel = root.Elements().FirstOrDefault(element => element.Name.LocalName == "channel");
        if (root.Name.LocalName is not ("rss" or "RDF") || channel is null)
        {
            return null;
        }

        var items = channel.Elements().Concat(root.Elements())
            .Where(element => element.Name.LocalName == "item")
            .Take(MaxItems)
            .Select(item => new RssItem(
                Clip(Child(item, "title")),
                Link(Child(item, "link"), feedUri),
                Date(Child(item, "pubDate") ?? Child(item, "date"))));
        return (Clip(Child(channel, "title")), [.. items]);
    }

    private static string? Child(XElement element, string name) =>
        element.Elements().FirstOrDefault(child => child.Name.LocalName == name)?.Value;

    // An entry's own page: the link marked "alternate" (or with no rel), else the first.
    private static string? AtomLink(XElement entry)
    {
        var links = entry.Elements(Atom + "link").ToList();
        var alternate = links.FirstOrDefault(link => (string?)link.Attribute("rel") is null or "alternate") ?? links.FirstOrDefault();
        return (string?)alternate?.Attribute("href");
    }

    private static string Clip(string? text)
    {
        var clean = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length > MaxTitleLength ? clean[..MaxTitleLength] + "…" : clean;
    }

    private static string? Link(string? text, Uri? feedUri)
    {
        var link = text?.Trim();
        // A path (/posts/1) is relative here, though Unix would read it as a file name.
        var uri = link is { Length: > 0 } && link[0] != '/' && Uri.TryCreate(link, UriKind.Absolute, out var absolute) ? absolute
            : feedUri is not null && Uri.TryCreate(feedUri, link, out var relative) ? relative
            : null;
        return uri is not null && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? uri.AbsoluteUri : null;
    }

    private static DateTimeOffset? Date(string? text) =>
        DateTimeOffset.TryParse(text?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
}
