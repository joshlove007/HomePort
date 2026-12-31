using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using HomePort.Integrations.Indexers;

namespace HomePort.Integrations.Jackett;

/// <summary>An indexer Jackett has set up: its id, name and kind (<c>public</c>, <c>private</c>, <c>semi-private</c>).</summary>
public sealed record JackettIndexer(string Id, string Name, string? Kind);

/// <summary>What Jackett answered to the indexer list: the status and, for a readable 2xx answer, the indexers.</summary>
public sealed record JackettIndexersAnswer(HttpStatusCode Status, IReadOnlyList<JackettIndexer>? Indexers);

/// <summary>How sending a result to Jackett's blackhole went.</summary>
public enum JackettBlackholeOutcome
{
    Saved,

    /// <summary>Jackett refused the API key.</summary>
    Refused,

    /// <summary>Jackett answered but didn't save it (no blackhole folder, the indexer failed...).</summary>
    Failed,
}

/// <summary>
/// Jackett's API, from its public documentation and README: the JSON search over every configured indexer
/// (<c>GET api/v2.0/indexers/all/results?apikey=&amp;Query=</c>), the Torznab indexer list
/// (<c>.../all/results/torznab/api?t=indexers&amp;configured=true</c>) and the blackhole download
/// (<c>GET bh/&lt;indexer&gt;/?jackett_apikey=&amp;path=&amp;file=</c>, which saves the result in Jackett's blackhole folder
/// and answers <c>{"result": "success"}</c>). Jackett only takes the API key in the query string, so a request URL here
/// always holds it: never log one, and log an exception's type, never its message. The links Jackett returns carry the
/// key too; none of them leave this class except the blackhole link, without it.
/// </summary>
public sealed partial class JackettClient(HttpClient http)
{
    /// <summary>A search over many indexers can return a few thousand results; a few MB of JSON.</summary>
    public const int MaxResponseBytes = 16 * 1024 * 1024;

    public const int MaxResults = 500;

    public const int MaxIndexers = 500;

    /// <summary>The longest blackhole link accepted back from a browser.</summary>
    public const int MaxLinkLength = 8192;

    /// <summary>The search over every configured indexer. Throws when Jackett can't be reached or doesn't finish in time.</summary>
    public async Task<IndexerSearchAnswer> SearchAsync(string apiKey, string query, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"api/v2.0/indexers/all/results?apikey={Uri.EscapeDataString(apiKey)}&Query={Uri.EscapeDataString(query)}");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        if (JsonFields.Parse(answer.Body) is not { ValueKind: JsonValueKind.Object } body ||
            JsonFields.Get(body, "Results") is not { ValueKind: JsonValueKind.Array })
        {
            // Not a search answer ({} or an error object), as opposed to one with no results ([]).
            return new IndexerSearchAnswer(answer.Status, null);
        }

        var indexers = JsonFields.Objects(JsonFields.Get(body, "Indexers")).ToList();
        var releases = JsonFields.Objects(JsonFields.Get(body, "Results")).Select(Release).OfType<IndexerRelease>().Take(MaxResults).ToList();
        // ManualSearchResultIndexerStatus: 1 is an error.
        return new IndexerSearchAnswer(answer.Status, releases, indexers.Count, indexers.Count(i => JsonFields.Int(i, "Status") == 1));
    }

    /// <summary>The configured indexers, from Torznab's <c>t=indexers</c>; also the settings page's connection test.</summary>
    public async Task<JackettIndexersAnswer> GetIndexersAsync(string apiKey, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"api/v2.0/indexers/all/results/torznab/api?apikey={Uri.EscapeDataString(apiKey)}&t=indexers&configured=true");
        var answer = await CappedResponse.SendAsync(http, request, MaxResponseBytes, cancellationToken);
        return new JackettIndexersAnswer(answer.Status, answer.Body is null ? null : Indexers(answer.Body));
    }

    /// <summary>
    /// Asks Jackett to save a result in its blackhole folder. <paramref name="link"/> comes from
    /// <see cref="ParseBlackholeLink"/>, so it can only name Jackett's own blackhole route.
    /// </summary>
    public async Task<JackettBlackholeOutcome> SendToBlackholeAsync(string apiKey, JackettBlackholeLink link, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(link);
        var query = $"jackett_apikey={Uri.EscapeDataString(apiKey)}&path={Uri.EscapeDataString(link.Path)}";
        if (link.File is { } file)
        {
            query += "&file=" + Uri.EscapeDataString(file);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"bh/{Uri.EscapeDataString(link.Indexer)}/?{query}");
        var answer = await CappedResponse.SendAsync(http, request, 64 * 1024, cancellationToken);
        if (answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return JackettBlackholeOutcome.Refused;
        }

        return JsonFields.Parse(answer.Body) is { } body && JsonFields.Text(body, "result") == "success"
            ? JackettBlackholeOutcome.Saved
            : JackettBlackholeOutcome.Failed;
    }

    /// <summary>
    /// A blackhole link as a browser sends it back: relative to Jackett's base URL (<c>bh/&lt;indexer&gt;/?path=...</c>, as
    /// the search gives it) or absolute on the configured scheme, host and port, under its base path. Anything else is
    /// null: another host, another route of Jackett, dot segments that leave the base path. Only the indexer id and the
    /// <c>path</c> and <c>file</c> parameters are kept; an API key in it is ignored (the stored one is sent).
    /// </summary>
    public static JackettBlackholeLink? ParseBlackholeLink(Uri baseUri, string? link)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (string.IsNullOrWhiteSpace(link) || link.Length > MaxLinkLength || link.Any(char.IsControl) || link.Contains('\\', StringComparison.Ordinal) ||
            !Uri.TryCreate(baseUri, link.Trim(), out var target) ||
            !string.Equals(target.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !IntegrationServer.HasValidHost(target) ||
            !string.Equals(target.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            target.Port != baseUri.Port || target.UserInfo.Length > 0 ||
            !target.AbsolutePath.StartsWith(baseUri.AbsolutePath + "bh/", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = target.AbsolutePath[(baseUri.AbsolutePath.Length + 3)..].TrimEnd('/');
        if (!IndexerId().IsMatch(rest))
        {
            return null;
        }

        var parameters = Parameters(target.Query);
        return parameters.GetValueOrDefault("path") is { Length: > 0 and <= 4096 } path && ProtectedPath().IsMatch(path)
            ? new JackettBlackholeLink(rest, path, parameters.GetValueOrDefault("file") is { Length: > 0 and <= 500 } file ? file : null)
            : null;
    }

    /// <summary>A result Jackett returned, or null without a title. Its blackhole link loses the host and the API key.</summary>
    private static IndexerRelease? Release(JsonElement result)
    {
        if (JsonFields.Text(result, "Title") is not { } title)
        {
            return null;
        }

        return new IndexerRelease
        {
            Title = title,
            Indexer = JsonFields.Text(result, "Tracker", 100),
            Category = JsonFields.Text(result, "CategoryDesc", 100),
            Size = JsonFields.Long(result, "Size") is >= 0 and var size ? size : null,
            Seeders = JsonFields.Int(result, "Seeders") is >= 0 and var seeders ? seeders : null,
            Peers = JsonFields.Int(result, "Peers") is >= 0 and var peers ? peers : null,
            Grabs = JsonFields.Int(result, "Grabs") is >= 0 and var grabs ? grabs : null,
            Published = JsonFields.Date(result, "PublishDate"),
            Protocol = "torrent",
            DetailsUrl = IndexerLinks.SafeDetails(JsonFields.Text(result, "Details", IndexerLinks.MaxUrlLength)),
            BlackholeLink = RelativeBlackholeLink(JsonFields.Text(result, "BlackholeLink", MaxLinkLength)),
        };
    }

    /// <summary>
    /// Jackett's absolute blackhole link (built from the host it was asked on, or its own base URL override) as
    /// <c>bh/&lt;indexer&gt;/?path=..&amp;file=..</c>: no host, no API key.
    /// </summary>
    internal static string? RelativeBlackholeLink(string? link)
    {
        if (link is null || !Uri.TryCreate(link, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var at = uri.AbsolutePath.LastIndexOf("/bh/", StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var indexer = uri.AbsolutePath[(at + 4)..].TrimEnd('/');
        var parameters = Parameters(uri.Query);
        if (!IndexerId().IsMatch(indexer) || parameters.GetValueOrDefault("path") is not { Length: > 0 } path || !ProtectedPath().IsMatch(path))
        {
            return null;
        }

        var relative = $"bh/{indexer}/?path={Uri.EscapeDataString(path)}";
        return parameters.GetValueOrDefault("file") is { Length: > 0 } file ? relative + "&file=" + Uri.EscapeDataString(file) : relative;
    }

    private static Dictionary<string, string> Parameters(string query)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var name = Unescape(parts[0]);
            if (!parameters.ContainsKey(name))
            {
                parameters[name] = parts.Length > 1 ? Unescape(parts[1]) : string.Empty;
            }
        }

        return parameters;
    }

    private static string Unescape(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    /// <summary>The indexers in Torznab's <c>&lt;indexers&gt;</c> list; null when it isn't one.</summary>
    internal static List<JackettIndexer>? Indexers(byte[] body)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(body);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (Exception exception) when (exception is XmlException or DecoderFallbackException)
        {
            return null;
        }

        if (document.Root?.Name.LocalName != "indexers")
        {
            return null;
        }

        return [.. document.Root.Elements("indexer")
            .Select(indexer => (Id: (string?)indexer.Attribute("id"), Name: indexer.Element("title")?.Value.Trim(), Kind: indexer.Element("type")?.Value.Trim()))
            .Where(indexer => !string.IsNullOrWhiteSpace(indexer.Id))
            .Take(MaxIndexers)
            .Select(indexer => new JackettIndexer(Cut(indexer.Id!, 100), Cut(string.IsNullOrEmpty(indexer.Name) ? indexer.Id! : indexer.Name, 100),
                string.IsNullOrEmpty(indexer.Kind) ? null : Cut(indexer.Kind, 40)))];
    }

    private static string Cut(string value, int max) => value.Length > max ? value[..max] : value;

    /// <summary>Jackett's indexer ids: lower-case letters, digits, dashes, dots and underscores.</summary>
    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex IndexerId();

    /// <summary>The <c>path</c> parameter: the remote link, encrypted by Jackett and base64url-encoded.</summary>
    [GeneratedRegex("^[A-Za-z0-9_=-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ProtectedPath();
}

/// <summary>A result's blackhole download, checked by <see cref="JackettClient.ParseBlackholeLink"/>: the indexer id and Jackett's own parameters.</summary>
public sealed record JackettBlackholeLink(string Indexer, string Path, string? File);
