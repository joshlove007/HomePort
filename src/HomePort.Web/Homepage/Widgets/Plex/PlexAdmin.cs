using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Plex;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.Plex;

/// <summary>What the Plex settings page submits: the settings, and the two secrets as typed (<c>***Secure***</c> = unchanged).</summary>
internal sealed record PlexForm(PlexSettings Settings, string? Token, string? MachineId, PlexSearch? Search = null);

/// <summary>The card's search box: on or off, and the highest group id that gets it.</summary>
internal sealed record PlexSearch(bool On, int GroupId);

/// <summary>What a connection test found.</summary>
internal sealed record PlexTestResult(string? MachineId, IReadOnlyList<PlexLibrarySection> Sections);

/// <summary>
/// The Plex settings page's actions, testable without a browser. Each one re-reads the caller (active session, not
/// locked, still a co-admin) in its own scope first. Where HomePort sends the token (URL, certificate checks), the
/// token itself, the machine id, the Plex tab and whose names and addresses are shown are admin-only: a co-admin who
/// could change the URL could send the stored token to a server of their own.
/// </summary>
internal static partial class PlexAdmin
{
    public const int MaxRefreshMs = 86_400_000;

    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The longest a settings page action may take altogether (database reads included), so the page never stays busy.</summary>
    public static readonly TimeSpan PageTimeout = TestTimeout + TimeSpan.FromSeconds(5);

    public const string TimedOutMessage = "Plex didn't answer in time. Check the URL and try again.";

    /// <summary>Validates and saves the form in one transaction, then records which settings changed (names only).</summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, PlexForm form, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        return await AdminWrite.RunAsync(db, async () =>
        {
            if (await AdminPage.ResolveCallerAsync(db, opener, time.GetUtcNow().UtcDateTime, cancellationToken) is not { } caller)
            {
                return AdminError.NotAuthorized;
            }

            var isAdmin = caller.GroupId == GroupLevels.Admin;
            if (await ValidateAsync(db, form, isAdmin, cancellationToken) is { } error)
            {
                return error;
            }

            var stored = await store.GetAsync<PlexSettings>(PlexSettings.Section, cancellationToken);
            var next = Merge(stored, form.Settings, isAdmin);
            var changed = Changed(stored, next);
            await store.SaveAsync(PlexSettings.Section, next, cancellationToken);
            if (isAdmin)
            {
                if (!SecretStore.KeepsStored(form.Token))
                {
                    changed.Add("token");
                }

                await secrets.ApplyAsync(PlexSettings.TokenSecret, form.Token?.Trim(), cancellationToken);
                if (form.MachineId?.Trim() is { } machineId && !SecretStore.IsMasked(machineId) &&
                    machineId != (await secrets.GetAsync(PlexSettings.MachineIdSecret, cancellationToken) ?? string.Empty))
                {
                    changed.Add("machineId");
                    await secrets.ApplyAsync(PlexSettings.MachineIdSecret, machineId, cancellationToken);
                }

                if (form.Search is { } search && await SaveSearchAsync(db, store, search, cancellationToken))
                {
                    changed.Add("search");
                }
            }

            AdminAudit.Add(db, caller, time, "homepage.plex.update", changed.Count > 0 ? $"Plex settings: {string.Join(", ", changed)}" : "Plex settings: no changes");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Admin only: connects with the URL and certificate options as typed and the typed token (or the stored one when
    /// it's left masked), and returns the server's machine id and libraries. Nothing is saved.
    /// </summary>
    public static async Task<(PlexTestResult? Result, string? Error)> TestAsync(
        IServiceProvider services, CurrentUser opener, PlexSettings typed, string? typedToken, CancellationToken cancellationToken)
    {
        var caller = await ResolveAsync(services, opener, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (null, caller is null ? AdminError.NotAuthorized.Message : "Only admins can test the connection.");
        }

        var token = SecretStore.KeepsStored(typedToken)
            ? await services.GetRequiredService<SecretStore>().GetAsync(PlexSettings.TokenSecret, cancellationToken)
            : typedToken.Trim();
        var (result, error, _) = await ConnectAsync(services, typed, token, includeMachineId: true, cancellationToken);
        return (result, error);
    }

    /// <summary>
    /// <c>POST /api/v2/test/plex</c>: the same test against the saved server and token, which co-admins may run since
    /// they can't change where the token goes. Null when the URL or the token isn't set up.
    /// </summary>
    public static async Task<UpstreamOutcome?> TestSavedAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var saved = await PlexSource.ReadSavedAsync(services, cancellationToken);
        return (await ConnectAsync(services, saved.Settings, saved.Token, includeMachineId: true, cancellationToken)).Outcome;
    }

    /// <summary>The libraries of the saved server, for the exclusion lists; co-admins may use it, it only uses saved settings.</summary>
    public static async Task<(PlexTestResult? Result, string? Error)> LoadSectionsAsync(IServiceProvider services, CurrentUser opener, CancellationToken cancellationToken)
    {
        if (await ResolveAsync(services, opener, cancellationToken) is null)
        {
            return (null, AdminError.NotAuthorized.Message);
        }

        // The saved server and its token from one snapshot, so a save in between can't send the new token to the old address.
        var saved = await PlexSource.ReadSavedAsync(services, cancellationToken);
        var (result, error, _) = await ConnectAsync(services, saved.Settings, saved.Token, includeMachineId: false, cancellationToken);
        return (result, error);
    }

    /// <summary>A comma list of section ids, cleaned up; null when an entry isn't a section id.</summary>
    internal static string? NormalizeSectionList(string? list)
    {
        var ids = (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return ids.All(id => SectionId().IsMatch(id)) ? string.Join(',', ids.Distinct(StringComparer.Ordinal)) : null;
    }

    /// <summary>The server's machine id and libraries, or what went wrong in words and as an outcome (null when the URL or the token is missing).</summary>
    private static async Task<(PlexTestResult? Result, string? Error, UpstreamOutcome? Outcome)> ConnectAsync(
        IServiceProvider services, PlexSettings settings, string? token, bool includeMachineId, CancellationToken cancellationToken)
    {
        if (IntegrationServer.Create(settings.Url, settings.DisableCertCheck, settings.UseCustomCertificate, TestTimeout) is not { } server)
        {
            return (null, "Enter the Plex server's URL first.", null);
        }

        if (string.IsNullOrEmpty(token))
        {
            return (null, "Enter the Plex token first.", null);
        }

        var client = services.GetRequiredService<IntegrationClients>().Create<PlexClient>(PlexSource.ClientName, server);
        try
        {
            var machineId = includeMachineId ? await client.GetMachineIdAsync(token, cancellationToken) : null;
            var sections = await client.GetSectionsAsync(token, cancellationToken);
            return (new PlexTestResult(machineId, sections), null, UpstreamOutcome.Ok);
        }
        catch (HttpRequestException exception) when (exception.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            return (null, "Plex refused the token.", UpstreamOutcome.Refused);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Never the exception's text: it can hold the URL.
            return exception is HttpRequestException { StatusCode: { } status }
                ? (null, $"Plex answered {(int)status}.", UpstreamOutcome.BadAnswer)
                : (null, "Couldn't connect to Plex. Check the URL and the certificate options.", Upstream.OutcomeOf(exception));
        }
    }

    private static async Task<CurrentUser?> ResolveAsync(IServiceProvider services, CurrentUser opener, CancellationToken cancellationToken) =>
        await AdminPage.ResolveCallerAsync(services.GetRequiredService<HomePortDb>(), opener,
            services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);

    private static async Task<AdminError?> ValidateAsync(HomePortDb db, PlexForm form, bool isAdmin, CancellationToken cancellationToken)
    {
        var settings = form.Settings;
        if (isAdmin)
        {
            if (settings.Url.Trim().Length > 0 && IntegrationServer.Create(settings.Url) is null)
            {
                return AdminError.Invalid("plexURL");
            }

            if (settings.TabUrl.Trim().Length > 0 && PlexItems.TabBase(settings.TabUrl) is null)
            {
                return AdminError.Invalid("plexTabURL");
            }

            if (settings.TabName.Length > 100)
            {
                return AdminError.Invalid("plexTabName");
            }

            if (form.MachineId?.Trim() is { Length: > 0 } machineId && !SecretStore.IsMasked(machineId) && !MachineId().IsMatch(machineId))
            {
                return AdminError.Invalid("plexID");
            }
        }

        if (NormalizeSectionList(settings.StreamsExclude) is null)
        {
            return AdminError.Invalid("homepagePlexStreamsExclude");
        }

        if (NormalizeSectionList(settings.RecentExclude) is null)
        {
            return AdminError.Invalid("homepagePlexRecentExclude");
        }

        if (!IsRefresh(settings.StreamRefreshMs))
        {
            return AdminError.Invalid("homepageStreamRefresh");
        }

        if (!IsRefresh(settings.RecentRefreshMs))
        {
            return AdminError.Invalid("homepageRecentRefresh");
        }

        if (settings.RecentLimit is < 1 or > PlexSource.MaxRecentPerType)
        {
            return AdminError.Invalid("homepageRecentLimit");
        }

        if (settings.CacheImageSize is < 1 or > 3)
        {
            return AdminError.Invalid("cacheImageSize");
        }

        int[] groups = [settings.StreamsGroupId, settings.RecentGroupId, settings.PlaylistGroupId, settings.ShowStreamNamesGroupId, settings.ShowStreamNamesWithoutIpGroupId,
            form.Search?.GroupId ?? GroupLevels.AnySignedIn];
        var known = await db.Groups.AsNoTracking().Select(group => group.Id).ToListAsync(cancellationToken);
        return groups.All(id => id == GroupLevels.AnySignedIn || known.Contains(id)) ? null : AdminError.Invalid("Group");
    }

    private static bool IsRefresh(int ms) => ms == 0 || ms is >= HomepageCards.MinRefreshMs and <= MaxRefreshMs;

    /// <summary>
    /// The card's search box, kept where the search route and <c>/api/v2/launch</c> read it: Organizr's media search
    /// keys (<c>mediaSearch</c>, <c>mediaSearchAuth</c>) in the settings HomePort keeps as imported. Switching it on
    /// also names Plex as the search server when none is set. True when something changed.
    /// </summary>
    private static async Task<bool> SaveSearchAsync(HomePortDb db, SettingsStore store, PlexSearch search, CancellationToken cancellationToken)
    {
        var (on, level) = await PlexEndpoints.ReadMediaSearchAsync(db, cancellationToken);
        if (on == search.On && (!search.On || level == search.GroupId))
        {
            return false;
        }

        var bag = await store.GetAsync<Dictionary<string, JsonNode?>>(HomePort.Import.SettingsMap.UnmappedSection, cancellationToken);
        bag[PlexEndpoints.MediaSearchKey] = search.On;
        bag[PlexEndpoints.MediaSearchAuthKey] = search.GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (search.On && string.IsNullOrWhiteSpace(bag.GetValueOrDefault(MediaSearchTypeKey)?.ToString()))
        {
            bag[MediaSearchTypeKey] = "plex";
        }

        await store.SaveAsync(HomePort.Import.SettingsMap.UnmappedSection, bag, cancellationToken);
        return true;
    }

    private const string MediaSearchTypeKey = "mediaSearchType";

    /// <summary>The stored settings with what the caller may change taken from the form.</summary>
    private static PlexSettings Merge(PlexSettings stored, PlexSettings form, bool isAdmin)
    {
        var next = JsonSerializer.Deserialize<PlexSettings>(JsonSerializer.Serialize(stored, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        next.Streams = form.Streams;
        next.StreamsGroupId = form.StreamsGroupId;
        next.StreamsExclude = NormalizeSectionList(form.StreamsExclude)!;
        next.Recent = form.Recent;
        next.RecentGroupId = form.RecentGroupId;
        next.RecentExclude = NormalizeSectionList(form.RecentExclude)!;
        next.Playlist = form.Playlist;
        next.PlaylistGroupId = form.PlaylistGroupId;
        next.StreamRefreshMs = form.StreamRefreshMs;
        next.RecentRefreshMs = form.RecentRefreshMs;
        next.RecentLimit = form.RecentLimit;
        next.CacheImageSize = form.CacheImageSize;
        if (isAdmin)
        {
            next.Url = form.Url.Trim();
            next.TabUrl = form.TabUrl.Trim();
            next.TabName = form.TabName.Trim();
            next.DisableCertCheck = form.DisableCertCheck;
            next.UseCustomCertificate = form.UseCustomCertificate;
            next.ShowStreamNames = form.ShowStreamNames;
            next.ShowStreamNamesGroupId = form.ShowStreamNamesGroupId;
            next.ShowStreamNamesWithoutIp = form.ShowStreamNamesWithoutIp;
            next.ShowStreamNamesWithoutIpGroupId = form.ShowStreamNamesWithoutIpGroupId;
            next.UseCustomStreamNames = form.UseCustomStreamNames;
        }

        return next;
    }

    private static List<string> Changed(PlexSettings before, PlexSettings after)
    {
        var old = JsonSerializer.SerializeToNode(before, JsonSerializerOptions.Web)!.AsObject();
        var now = JsonSerializer.SerializeToNode(after, JsonSerializerOptions.Web)!.AsObject();
        return [.. now.Where(pair => !JsonNode.DeepEquals(pair.Value, old[pair.Key])).Select(pair => pair.Key)];
    }

    [GeneratedRegex("^[0-9]{1,12}\\z")]
    private static partial Regex SectionId();

    [GeneratedRegex("^[A-Za-z0-9-]{1,100}\\z")]
    private static partial Regex MachineId();
}
