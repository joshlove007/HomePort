namespace HomePort.Web.Homepage.Widgets.Indexers;

/// <summary>
/// One indexer search widget (Jackett, Prowlarr) as the shared search routes, compat routes and settings page see it:
/// its names, where its settings and API key live, and Organizr's keys for them.
/// </summary>
/// <param name="Type">The widget type, also the route segment and the HTTP client name (<c>jackett</c>).</param>
/// <param name="Title">The app's name as shown.</param>
/// <param name="UrlKey">Organizr's URL key, named when it's missing (<c>jackettURL</c>, <c>prowlarrURL</c>).</param>
/// <param name="TokenKey">Organizr's API key key (<c>jackettToken</c>, <c>prowlarrToken</c>).</param>
/// <param name="BlackholeKey">Organizr's switch for sending results on (<c>homepageJackettBackholeDownload</c>).</param>
/// <param name="SendLabel">The button that sends a result on.</param>
/// <param name="Sent">What the snackbar-style message says after it worked.</param>
/// <param name="UrlExample">A placeholder URL for the settings page.</param>
public sealed record IndexerApp(string Type, string Title, string UrlKey, string TokenKey, string BlackholeKey, string SendLabel, string Sent, string UrlExample)
{
    public static readonly IndexerApp Jackett = new("jackett", "Jackett", "jackettURL", "jackettToken", "homepageJackettBackholeDownload",
        "Send to blackhole", "Sent to Jackett's blackhole folder", "http://jackett.lan:9117");

    public static readonly IndexerApp Prowlarr = new("prowlarr", "Prowlarr", "prowlarrURL", "prowlarrToken", "homepageProwlarrBackholeDownload",
        "Send to download client", "Sent to Prowlarr's download client", "http://prowlarr.lan:9696");

    /// <summary>The settings section (<c>homepage.jackett</c>).</summary>
    public string Section => "homepage." + Type;

    /// <summary>The API key in the secret store (<c>homepage.jackett.apiKey</c>).</summary>
    public string ApiKeySecret => Section + ".apiKey";

    /// <summary>The integration client's name.</summary>
    public string ClientName => Type;
}
