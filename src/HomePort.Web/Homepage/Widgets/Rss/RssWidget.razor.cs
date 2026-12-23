using HomePort.Integrations;
using HomePort.Integrations.Rss;
using HomePort.Web.Homepage.Widgets.AppCards;

namespace HomePort.Web.Homepage.Widgets.Rss;

/// <summary>The RSS card: a feed's newest entries (RSS or Atom), each a link with its date. The URL is the feed itself.</summary>
public partial class RssWidget
{
    public const string TypeId = "rss";

    internal static readonly AppCardApp App = new(
        TypeId, "RSS", "https://example.com/feed.xml", FetchAsync,
        UrlLabel: "Feed URL", HasLimit: true, ServerOf: FeedServer, LinkToUrl: false);

    internal override AppCardApp AppCard => App;

    /// <summary>The feed's site, as the server to call; null unless the URL is a whole http(s) address without a user name.</summary>
    internal static IntegrationServer? FeedServer(AppCardSettings settings) =>
        Feed(settings) is { } feed ? IntegrationServer.Create(feed.GetLeftPart(UriPartial.Authority), settings.DisableCertCheck, settings.UseCustomCertificate) : null;

    private static Uri? Feed(AppCardSettings settings) =>
        Uri.TryCreate(settings.Url.Trim(), UriKind.Absolute, out var feed) && (feed.Scheme == Uri.UriSchemeHttp || feed.Scheme == Uri.UriSchemeHttps) &&
        feed.Host.Length > 0 && feed.UserInfo.Length == 0
            ? feed
            : null;

    private static async Task<AppCardReading> FetchAsync(AppCardFetch fetch)
    {
        // Relative to the feed's site, and starting with . so a colon in the first segment (/tag:news/) isn't read as a
        // scheme. Nothing is trimmed: //feeds/news.xml is a different path from /feeds/news.xml.
        var target = "." + Feed(fetch.Settings)!.PathAndQuery;
        var answer = await fetch.Client<RssClient>(TypeId).GetAsync(target, fetch.Cancel);
        if (answer.Items is not { } items)
        {
            return AppCardReading.Failed(answer.Status);
        }

        var lines = items
            .Where(item => item.Title.Length > 0 || item.Link is not null)
            .Take(Math.Clamp(fetch.Settings.Limit, 1, AppCardAdmin.MaxLimit))
            .Select(item => new AppCardLine(item.Title.Length > 0 ? item.Title : new Uri(item.Link!).Host, string.Empty, item.Link, item.Published))
            .ToList();
        return new AppCardReading(UpstreamOutcome.Ok, lines, string.IsNullOrEmpty(answer.Title) ? null : answer.Title);
    }
}
