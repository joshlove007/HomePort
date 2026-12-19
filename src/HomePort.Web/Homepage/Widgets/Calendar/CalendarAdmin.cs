using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage.Widgets.Arr;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.Calendar;

/// <summary>What the calendar settings page edits. Feed addresses are <c>***Secure***</c> while left as stored.</summary>
internal sealed class CalendarForm
{
    public int PastDays { get; set; }

    public int FutureDays { get; set; }

    public string DefaultView { get; set; } = "month";

    public int FirstDay { get; set; }

    public string TimeFormat { get; set; } = CalendarTimeFormat.Default;

    public int Limit { get; set; }

    public int RefreshSeconds { get; set; }

    public string SonarrColor { get; set; } = CalendarColors.Blue;

    public string RadarrColor { get; set; } = CalendarColors.Orange;

    public string LidarrColor { get; set; } = CalendarColors.Green;

    public string CouchpotatoColor { get; set; } = CalendarColors.Teal;

    public string SickrageColor { get; set; } = CalendarColors.Indigo;

    public string TraktColor { get; set; } = CalendarColors.Red;

    public bool IcalDisableCertCheck { get; set; }

    public bool IcalUseCustomCertificate { get; set; }

    public List<CalendarFeedForm> Feeds { get; set; } = [];
}

/// <summary>One feed on the settings page. <see cref="StoredIndex"/> is its place in the stored list, null for a new one.</summary>
internal sealed class CalendarFeedForm
{
    public int? StoredIndex { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Address { get; set; } = string.Empty;

    /// <summary>The stored address's host, the only part of it the page shows.</summary>
    public string? Host { get; set; }

    public string Color { get; set; } = CalendarColors.Purple;

    public int GroupId { get; set; } = GroupLevels.Guest;
}

/// <summary>
/// The calendar settings page's rules, testable without a browser. Every action re-reads the caller first. The feed
/// addresses can hold a private token, so they're a write-only secret, and only admins add, remove or change feeds,
/// change the certificate options or test the feeds; co-admins change how the calendar looks (window, view, colours,
/// names, who sees each feed). A stored address is never sent over a weaker certificate check without being typed again.
/// </summary>
internal static class CalendarAdmin
{
    public const int MaxNameLength = 60;

    public const string OnlyAdminsFeeds = "Only admins can add, remove or change the address of iCal feeds.";

    public const string OnlyAdminsTest = "Only admins can test the feeds.";

    /// <summary>The longest a test of every feed may take.</summary>
    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    public const string ReenterAddresses = "Enter the feed addresses again when you weaken the certificate check.";

    public static IReadOnlyList<string> Views { get; } = ["month", "week", "agenda"];

    public static CalendarForm FormOf(CalendarSettings settings, string? addresses) => new()
    {
        PastDays = settings.PastDays,
        FutureDays = settings.FutureDays,
        DefaultView = settings.View(),
        FirstDay = settings.WeekStart(),
        TimeFormat = string.IsNullOrWhiteSpace(settings.TimeFormat) ? CalendarTimeFormat.Default : settings.TimeFormat,
        Limit = settings.EffectiveLimit(),
        RefreshSeconds = settings.RefreshMs / 1000,
        SonarrColor = settings.ColorOf("sonarr"),
        RadarrColor = settings.ColorOf("radarr"),
        LidarrColor = settings.ColorOf("lidarr"),
        CouchpotatoColor = settings.ColorOf("couchpotato"),
        SickrageColor = settings.ColorOf("sickrage"),
        TraktColor = settings.ColorOf("trakt"),
        IcalDisableCertCheck = settings.IcalDisableCertCheck,
        IcalUseCustomCertificate = settings.IcalUseCustomCertificate,
        Feeds = [.. settings.Feeds(CalendarSettings.Addresses(addresses)).Select(feed => new CalendarFeedForm
        {
            StoredIndex = feed.Index,
            Name = feed.Settings.Name,
            Address = SecretStore.Masked,
            Host = IcalAddress.Host(feed.Url),
            Color = feed.Settings.Color,
            GroupId = feed.Settings.GroupId,
        })],
    };

    /// <summary>Saves the form in one transaction as the caller is now, merging into the shared section, with an audit entry.</summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, CalendarForm form, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var settings = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        return await AdminWrite.RunAsync(db, async () =>
        {
            if (await AdminPage.ResolveCallerAsync(db, opener, time.GetUtcNow().UtcDateTime, cancellationToken) is not { } caller)
            {
                return AdminError.NotAuthorized;
            }

            if ((Validate(form) ?? await ValidateGroupsAsync(db, form, cancellationToken)) is { } invalid)
            {
                return invalid;
            }

            var saved = await settings.GetAsync<CalendarSettings>(CalendarSettings.Section, cancellationToken);
            var stored = CalendarSettings.Addresses(await secrets.GetAsync(CalendarSettings.IcalSecret, cancellationToken));
            var isAdmin = caller.GroupId == GroupLevels.Admin;
            var (addresses, error) = isAdmin
                ? Addresses(form, saved, stored)
                : CoAdminAddresses(form, saved, stored);
            if (error is not null)
            {
                return error;
            }

            var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(CalendarSettings.Section, cancellationToken);
            section["pastDays"] = form.PastDays;
            section["futureDays"] = form.FutureDays;
            section["defaultView"] = form.DefaultView;
            section["firstDay"] = form.FirstDay;
            section["timeFormat"] = form.TimeFormat.Trim();
            section["limit"] = form.Limit;
            section["refreshMs"] = form.RefreshSeconds * 1000;
            section["sonarrColor"] = form.SonarrColor;
            section["radarrColor"] = form.RadarrColor;
            section["lidarrColor"] = form.LidarrColor;
            section["couchpotatoColor"] = form.CouchpotatoColor;
            section["sickrageColor"] = form.SickrageColor;
            section["traktColor"] = form.TraktColor;
            section["icalFeeds"] = JsonSerializer.SerializeToNode(form.Feeds.Select(feed => new IcalFeedSettings
            {
                Name = feed.Name.Trim(),
                Color = feed.Color,
                GroupId = feed.GroupId,
            }).ToList(), JsonSerializerOptions.Web);
            if (isAdmin)
            {
                section["icalDisableCertCheck"] = form.IcalDisableCertCheck;
                section["icalUseCustomCertificate"] = form.IcalUseCustomCertificate;
            }

            await settings.SaveAsync(CalendarSettings.Section, section, cancellationToken);
            var joined = string.Join(',', addresses);
            var feedsChanged = joined != string.Join(',', stored);
            if (feedsChanged)
            {
                await secrets.ApplyAsync(CalendarSettings.IcalSecret, joined, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.update", feedsChanged ? "Calendar settings and iCal feeds" : "Calendar settings");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Admin only, since it calls whatever address is typed: downloads every feed of the form once, uncached, and says
    /// how each went. Stored addresses are used for feeds left as they are. Never an exception's text or an address.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IServiceProvider services, CurrentUser opener, CalendarForm form, CancellationToken cancellationToken)
    {
        var time = services.GetRequiredService<TimeProvider>();
        var caller = await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), opener, time.GetUtcNow().UtcDateTime, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (false, caller is null ? AdminError.NotAuthorized.Message : OnlyAdminsTest);
        }

        if (Validate(form) is { } invalid)
        {
            return (false, invalid.Message);
        }

        var saved = await CalendarSource.ReadSavedAsync(services, cancellationToken);
        var (addresses, error) = Addresses(form, saved.Settings, CalendarSettings.Addresses(saved.IcalAddresses));
        if (error is not null)
        {
            return (false, error.Message);
        }

        if (addresses.Count == 0)
        {
            return (false, "Add a feed first.");
        }

        var settings = new CalendarSettings { IcalDisableCertCheck = form.IcalDisableCertCheck, IcalUseCustomCertificate = form.IcalUseCustomCertificate };
        var window = CalendarWindow.For(time.GetUtcNow(), time.LocalTimeZone, form.PastDays, form.FutureDays);
        var clients = services.GetRequiredService<IntegrationClients>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(CalendarAdmin));
        var timeout = IcalSource.Timeout(services);
        // Downloading and reading every feed together, within a bound even for a feed that's expensive to read.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TestTimeout);
        var readings = await Task.WhenAll(addresses.Select((address, index) =>
            IcalSource.FetchAsync(clients, timeout, new IcalFeed(index, address, new IcalFeedSettings()), settings, window, logger, limit.Token)));
        var lines = readings.Select((reading, index) =>
        {
            var name = string.IsNullOrWhiteSpace(form.Feeds[index].Name) ? $"Feed {index + 1}" : form.Feeds[index].Name.Trim();
            return reading.Outcome switch
            {
                UpstreamOutcome.Ok when reading.Partial => $"{name}: {reading.Events.Count} events in the calendar's days, but the feed is too big to show in full.",
                UpstreamOutcome.Ok => $"{name}: {reading.Events.Count} event{(reading.Events.Count == 1 ? string.Empty : "s")} in the calendar's days.",
                UpstreamOutcome.Refused => $"{name}: the server didn't accept the request (it may need a user name and password in the address).",
                UpstreamOutcome.BadAnswer => $"{name}: the server answered, but not with an iCal calendar of at most {IcalSource.MaxBytes / (1024 * 1024)} MB.",
                _ => $"{name}: couldn't be reached. Check the address and the certificate options.",
            };
        });
        return (readings.All(r => r.Outcome == UpstreamOutcome.Ok && !r.Partial), string.Join(' ', lines));
    }

    /// <summary>What anyone may change: the window, view, time format, limit, refresh, colours, names and groups.</summary>
    internal static AdminError? Validate(CalendarForm form)
    {
        if (form.PastDays is < 0 or > CalendarWindowSettingsMax || form.FutureDays is < 0 or > CalendarWindowSettingsMax)
        {
            return Invalid($"The calendar covers 0 to {CalendarWindowSettingsMax} days either way.");
        }

        if (!Views.Contains(form.DefaultView) || form.FirstDay is < 0 or > 6)
        {
            return AdminError.Invalid("View");
        }

        if (string.IsNullOrWhiteSpace(form.TimeFormat) || form.TimeFormat.Trim().Length > CalendarTimeFormat.MaxLength)
        {
            return Invalid($"Give a time format of at most {CalendarTimeFormat.MaxLength} characters.");
        }

        if (form.Limit is < 1 or > CalendarSettings.MaxLimit)
        {
            return Invalid($"Show 1 to {CalendarSettings.MaxLimit} events.");
        }

        if (new[] { form.SonarrColor, form.RadarrColor, form.LidarrColor, form.CouchpotatoColor, form.SickrageColor, form.TraktColor }.Concat(form.Feeds.Select(f => f.Color)).Any(c => !CalendarColors.IsValid(c)))
        {
            return AdminError.Invalid("Colour");
        }

        if (form.Feeds.Count > CalendarSettings.MaxFeeds)
        {
            return Invalid($"Add at most {CalendarSettings.MaxFeeds} iCal feeds.");
        }

        if (form.Feeds.Any(f => (f.Name?.Trim().Length ?? 0) > MaxNameLength))
        {
            return Invalid($"Keep feed names to {MaxNameLength} characters.");
        }

        return Upstream.CheckRefresh(form.RefreshSeconds * 1000);
    }

    private const int CalendarWindowSettingsMax = HomePort.Integrations.Arr.CalendarWindowSettings.MaxDays;

    private static async Task<AdminError?> ValidateGroupsAsync(HomePortDb db, CalendarForm form, CancellationToken cancellationToken)
    {
        var groups = await db.Groups.Select(g => g.Id).ToListAsync(cancellationToken);
        return form.Feeds.All(f => f.GroupId is GroupLevels.AnySignedIn or GroupLevels.Guest || groups.Contains(f.GroupId))
            ? null
            : AdminError.Invalid("Group");
    }

    /// <summary>
    /// An admin's new address list, by the form's order: a feed left as <c>***Secure***</c> keeps its stored address,
    /// unless the certificate check gets weaker; anything else must be a usable address.
    /// </summary>
    internal static (IReadOnlyList<string> Addresses, AdminError? Error) Addresses(CalendarForm form, CalendarSettings saved, IReadOnlyList<string> stored)
    {
        var weaker = CertificateCheck.Weakens(
            (saved.IcalDisableCertCheck, saved.IcalUseCustomCertificate), (form.IcalDisableCertCheck, form.IcalUseCustomCertificate));
        var addresses = new List<string>();
        foreach (var (feed, number) in form.Feeds.Select((feed, index) => (feed, index + 1)))
        {
            if (SecretStore.KeepsStored(feed.Address))
            {
                if (feed.StoredIndex is not { } index || index < 0 || index >= stored.Count || stored[index].Length == 0)
                {
                    return ([], Invalid($"Enter the address of feed {number}."));
                }

                if (weaker)
                {
                    return ([], Invalid(ReenterAddresses));
                }

                addresses.Add(stored[index]);
                continue;
            }

            var address = feed.Address.Trim();
            if (!IcalAddress.TryParse(address, out _, out _))
            {
                return ([], Invalid($"Feed {number}: enter an http://, https:// or webcal:// address (without commas)."));
            }

            addresses.Add(address);
        }

        return (addresses, null);
    }

    /// <summary>A co-admin keeps the stored feeds as they are, in their order; they only rename, recolour or regroup them.</summary>
    private static (IReadOnlyList<string> Addresses, AdminError? Error) CoAdminAddresses(CalendarForm form, CalendarSettings saved, IReadOnlyList<string> stored)
    {
        var current = saved.Feeds(stored);
        var unchanged = form.Feeds.Count == current.Count &&
            form.Feeds.Zip(current).All(pair => SecretStore.KeepsStored(pair.First.Address) && pair.First.StoredIndex == pair.Second.Index) &&
            form.IcalDisableCertCheck == saved.IcalDisableCertCheck && form.IcalUseCustomCertificate == saved.IcalUseCustomCertificate;
        return unchanged ? ([.. current.Select(feed => feed.Url)], null) : ([], new AdminError(StatusCodes.Status403Forbidden, OnlyAdminsFeeds));
    }

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}
