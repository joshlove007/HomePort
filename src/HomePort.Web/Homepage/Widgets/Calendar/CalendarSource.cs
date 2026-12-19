using HomePort.Data;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Upcoming;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>The saved calendar settings and the iCal address list (a secret), read together.</summary>
internal sealed record CalendarSaved(CalendarSettings Settings, string? IcalAddresses)
{
    public IReadOnlyList<IcalFeed> Feeds() => Settings.Feeds(CalendarSettings.Addresses(IcalAddresses));
}

/// <summary>How reading one source went, from the most to the least telling when nothing could be read.</summary>
internal enum CalendarOutcome
{
    Ok,

    /// <summary>The app or feed refused the saved key or sign-in.</summary>
    Credentials,

    /// <summary>The saved settings can't work (an app server without its API key).</summary>
    Settings,

    /// <summary>It answered, but not with a calendar.</summary>
    BadAnswer,

    /// <summary>No answer.</summary>
    Unreachable,
}

/// <summary>One source of the calendar (an *arr app or an iCal feed) and what it gave; <see cref="Partial"/>: only part of it.</summary>
internal sealed record CalendarSourceResult(string Key, string Label, string Color, CalendarOutcome Outcome, IReadOnlyList<CalendarEvent> Events, bool Partial = false);

/// <summary>The merged calendar: every source the caller may see, and their events sorted by start, at most the limit.</summary>
internal sealed record CalendarResult(CalendarWindow Window, CalendarSettings Settings, IReadOnlyList<CalendarSourceResult> Sources, IReadOnlyList<CalendarEvent> Events, int Total)
{
    /// <summary>True when a source could be read, or there's none to read (nothing to show isn't a failure).</summary>
    public bool AnyOk => Sources.Count == 0 || Sources.Any(s => s.Outcome == CalendarOutcome.Ok);

    public IReadOnlyList<CalendarSourceResult> Failed => [.. Sources.Where(s => s.Outcome != CalendarOutcome.Ok)];

    /// <summary>The failure to report when nothing could be read: the most telling one.</summary>
    public CalendarOutcome Failure => Failed.Count == 0 ? CalendarOutcome.Ok : Failed.Min(s => s.Outcome);
}

/// <summary>
/// Merges the calendar from Sonarr, Radarr and Lidarr (read through <see cref="ArrSource"/>), the other apps' calendar
/// feeds (<see cref="CalendarFeed"/>: CouchPotato, SickRage, Trakt), each only when the caller passes that app's own card
/// gate (reads are shared and cached per app, so it costs the apps nothing extra), and the iCal feeds the caller's
/// group may see, for the card and the compat routes.
/// </summary>
internal static partial class CalendarSource
{
    /// <summary>The saved settings and addresses as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<CalendarSaved> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new CalendarSaved(
            await services.GetRequiredService<SettingsStore>().GetAsync<CalendarSettings>(CalendarSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(CalendarSettings.IcalSecret, cancellationToken)), cancellationToken);

    /// <summary>The request's snapshot, read inside the gate by <c>MissingSettingAsync</c>, so the card loads what was checked.</summary>
    public static Task<CalendarSaved> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>
    /// The calendar needs a source: an iCal feed, an *arr app with a URL and API key, or another app's calendar feed
    /// that's set up. Otherwise it reports <c>calendariCal</c>, Organizr's key for the feeds.
    /// </summary>
    public static async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        if ((await ReadSavedAsync(context)).Feeds().Count > 0)
        {
            return null;
        }

        foreach (var app in ArrApp.All)
        {
            // Inside the gate's snapshot, so this reads the same moment as the rest.
            var arr = await ArrSource.ReadSavedAsync(context.Services, app, context.Aborted);
            if (ArrSource.MissingSetting(app, arr.Settings, arr.Token) is null)
            {
                return null;
            }
        }

        var widgets = context.Services.GetRequiredService<HomepageWidgets>();
        foreach (var feed in context.Services.GetServices<CalendarFeed>())
        {
            // A context of the feed's own (its widget reads its own settings snapshot), within this gate's snapshot.
            if (widgets.Find(feed.Type) is { } widget &&
                await widget.Create().MissingSettingAsync(new HomepageWidgetContext(context.Http, context.Item, widget.SettingsSection, context.CallerGroupId)) is null)
            {
                return null;
            }
        }

        return IcalKey;
    }

    public const string IcalKey = "calendariCal";

    /// <summary>The calendar for the caller of <paramref name="context"/>; <paramref name="includeApps"/> false reads the iCal feeds only.</summary>
    public static async Task<CalendarResult> LoadAsync(HomepageWidgetContext context, bool includeApps = true)
    {
        var services = context.Services;
        var saved = await ReadSavedAsync(context);
        var settings = saved.Settings;
        var time = services.GetRequiredService<TimeProvider>();
        var window = CalendarWindow.For(time.GetUtcNow(), time.LocalTimeZone, settings.PastDays, settings.FutureDays);

        // The gates use the request's database, one at a time; the reads after them don't, so they run together.
        var apps = new List<(ArrApp App, ArrSaved Saved)>();
        var appFeeds = new List<(CalendarFeed Feed, HomepageWidgetContext Context)>();
        if (includeApps)
        {
            var widgets = services.GetRequiredService<HomepageWidgets>();
            foreach (var feed in services.GetServices<CalendarFeed>())
            {
                if (widgets.Find(feed.Type) is { } widget &&
                    await HomepageGate.CheckAsync(context.Http, widget, context.CallerGroupId) is ({ } feedContext, null))
                {
                    appFeeds.Add((feed, feedContext));
                }
            }

            foreach (var app in ArrApp.All)
            {
                if (widgets.Find(app.CalendarType) is not { } widget)
                {
                    continue;
                }

                var (appContext, failure) = await HomepageGate.CheckAsync(context.Http, widget, context.CallerGroupId);
                if (failure is null)
                {
                    apps.Add((app, await ArrSource.ReadSavedAsync(appContext!, app)));
                }
            }
        }

        var feeds = saved.Feeds().Where(feed => GroupLevels.Allows(context.CallerGroupId, feed.Settings.GroupId)).ToList();
        var reads = apps.Select(async entry => FromApp(entry.App, settings, (await ArrSource.CalendarAsync(services, entry.App, entry.Saved, context.Aborted)).Result))
            .Concat(appFeeds.Select(entry => FromAppFeedAsync(entry.Feed, entry.Context, settings, window, services)))
            .Concat(feeds.Select(async feed => FromFeed(feed, await IcalSource.ReadAsync(services, feed, settings, window, context.Aborted))));
        var sources = await Task.WhenAll(reads);
        var all = sources.SelectMany(source => source.Events).ToList();
        var events = ArrSource.NearestToToday(all, window, settings.EffectiveLimit());
        return new CalendarResult(window, settings, sources, events, all.Count);
    }

    /// <summary>Which source an event came from: the app, or <c>ical-&lt;place&gt;</c> for a feed (its id starts with that).</summary>
    public static string SourceKey(CalendarEvent calendarEvent) =>
        calendarEvent.Source == "ical" && calendarEvent.Id.IndexOf('-', 5) is var dash and > 5 ? calendarEvent.Id[..dash] : calendarEvent.Source;

    private static CalendarSourceResult FromApp(ArrApp app, CalendarSettings settings, ArrResult<CalendarEvent> result) =>
        new(app.Id, app.Name, settings.ColorOf(app.Id), Outcome(result), result.Items);

    /// <summary>
    /// One app feed, trimmed to the calendar's window (Trakt reads its own). A feed that fails in an unexpected way is
    /// that source's failure, never the whole calendar's; only its exception's type is logged.
    /// </summary>
    private static async Task<CalendarSourceResult> FromAppFeedAsync(CalendarFeed feed, HomepageWidgetContext feedContext, CalendarSettings settings, CalendarWindow window, IServiceProvider services)
    {
        ArrResult<CalendarEvent> result;
        try
        {
            result = await feed.ReadAsync(feedContext);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !feedContext.Aborted.IsCancellationRequested)
        {
            LogFeedFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(CalendarSource)), feed.Label, exception.GetType().Name);
            return new CalendarSourceResult(feed.Type, feed.Label, settings.ColorOf(feed.Type), CalendarOutcome.Unreachable, []);
        }

        return new CalendarSourceResult(feed.Type, feed.Label, settings.ColorOf(feed.Type), Outcome(result), [.. result.Items.Where(window.Contains)]);
    }

    private static CalendarOutcome Outcome(ArrResult<CalendarEvent> result) => result.AnyOk ? CalendarOutcome.Ok : result.Failure switch
    {
        ArrOutcome.Rejected => CalendarOutcome.Credentials,
        ArrOutcome.NotConfigured => CalendarOutcome.Settings,
        ArrOutcome.BadAnswer => CalendarOutcome.BadAnswer,
        _ => CalendarOutcome.Unreachable,
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The calendar couldn't read {Feed} ({Error}).")]
    private static partial void LogFeedFailed(ILogger logger, string feed, string error);

    private static CalendarSourceResult FromFeed(IcalFeed feed, IcalReading reading) =>
        new(feed.Key, feed.Settings.Name, feed.Settings.Color, reading.Outcome switch
        {
            UpstreamOutcome.Ok => CalendarOutcome.Ok,
            UpstreamOutcome.Refused => CalendarOutcome.Credentials,
            UpstreamOutcome.BadAnswer => CalendarOutcome.BadAnswer,
            _ => CalendarOutcome.Unreachable,
        }, reading.Events, reading.Partial);
}
