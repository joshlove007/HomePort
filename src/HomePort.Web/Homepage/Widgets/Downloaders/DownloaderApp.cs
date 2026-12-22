using HomePort.Data;
using HomePort.Integrations.Downloaders;

namespace HomePort.Web.Homepage.Widgets.Downloaders;

/// <summary>
/// One download client widget (SABnzbd, NZBGet, torrent clients, JDownloader) as the shared card, compat routes and settings
/// page see it: its names, where its settings and credential live, and how to read its queue. Each widget declares one
/// as its <c>App</c>.
/// </summary>
/// <param name="Type">The widget type, also the route segment and the HTTP client name (<c>sabnzbd</c>).</param>
/// <param name="Title">The app's name as shown (<c>SABnzbd</c>).</param>
/// <param name="Section">The settings section (<c>homepage.sabnzbd</c>).</param>
/// <param name="SecretName">The credential in the secret store (<c>homepage.sabnzbd.apiKey</c>).</param>
/// <param name="SecretLabel">What the credential is called on the settings page (<c>API key</c>, <c>Password</c>).</param>
/// <param name="Credentials">What the app checks, for messages (<c>API key</c>, <c>username and password</c>).</param>
/// <param name="UrlKey">Organizr's URL key, named when it's missing (<c>sabnzbdURL</c>).</param>
/// <param name="SecretKey">Organizr's credential key when the widget can't work without it (SABnzbd's API key), else null.</param>
/// <param name="UrlExample">A placeholder URL for the settings page.</param>
/// <param name="ItemNoun">One queue entry, for the summary line (<c>job</c>, <c>torrent</c>).</param>
/// <param name="CanPause">Whether the card offers pausing and resuming the whole queue (SABnzbd).</param>
/// <param name="ReadSettings">Reads the app's settings class from its section.</param>
/// <param name="Load">Reads the queue with these settings and this credential, keeping sessions in the given store.</param>
/// <param name="Note">A paragraph for the settings page about what the URL points at (JDownloader's bridge), or null.</param>
/// <param name="CompatContent">
/// The Organizr queue route's <c>content</c> for the queue and its listed entries, when it isn't the usual
/// <c>queueItems</c> and <c>historyItems</c> (JDownloader's LinkGrabber groups and status), or null.
/// </param>
public sealed record DownloaderApp(
    string Type,
    string Title,
    string Section,
    string SecretName,
    string SecretLabel,
    string Credentials,
    string UrlKey,
    string? SecretKey,
    string UrlExample,
    string ItemNoun,
    bool CanPause,
    Func<SettingsStore, CancellationToken, Task<DownloaderSettings>> ReadSettings,
    Func<IServiceProvider, DownloaderSessions, DownloaderSettings, string?, CancellationToken, Task<DownloaderSnapshot>> Load,
    string? Note = null,
    Func<DownloaderSnapshot, IReadOnlyList<DownloadItem>, Dictionary<string, object?>>? CompatContent = null);
