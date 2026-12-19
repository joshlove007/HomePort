using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Tautulli;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.Tautulli;

/// <summary>
/// What the Tautulli settings page does, testable without a browser. Each action re-reads the caller first. Where
/// HomePort sends the API key (the URL and certificate options), the key itself and the connection test are admin-only,
/// and even an admin must type the key again to send it to another address or with a weaker certificate check, so
/// nobody can point HomePort elsewhere and collect it.
/// </summary>
internal static partial class TautulliAdmin
{
    public const string ReenterKey = "Enter the API key again when you change the URL or weaken the certificate check.";

    public const string FailedMessage = "Something went wrong while talking to Tautulli. Check the URL and try again.";

    public const int MaxRefreshMs = HomepageRules.MaxRefreshSeconds * 1000;

    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The longest a test may take altogether (database reads included), so the page never stays busy.</summary>
    public static readonly TimeSpan PageTimeout = TestTimeout + TimeSpan.FromSeconds(5);

    /// <summary>
    /// Validates and saves the form in one transaction and records which settings changed (names only). Co-admins change
    /// the display options and groups; the connection and the key (as <see cref="SecretStore.ApplyAsync"/> takes it) stay
    /// as stored unless the caller is an admin.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, TautulliSettings form, string? apiKey, CancellationToken cancellationToken)
    {
        // Normalized once: the mask check, the re-entry rule and what's stored all see the same value.
        apiKey = apiKey?.Trim();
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

            var stored = await store.GetAsync<TautulliSettings>(TautulliSettings.Section, cancellationToken);
            var next = Merge(stored, form, isAdmin);
            if (isAdmin && KeepsKey(apiKey) && next.Url.Length > 0 && !MayKeepKey(stored, next) &&
                await secrets.ExistsAsync(TautulliSettings.ApiKeySecret, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterKey);
            }

            var changed = Changed(stored, next);
            await store.SaveAsync(TautulliSettings.Section, next, cancellationToken);
            if (isAdmin && !KeepsKey(apiKey))
            {
                changed.Add("apiKey");
                await secrets.ApplyAsync(TautulliSettings.ApiKeySecret, apiKey, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.tautulli.update",
                changed.Count > 0 ? $"Tautulli settings: {string.Join(", ", changed)}" : "Tautulli settings: no changes");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Admin only: reads the stats with the URL and certificate options as typed and the typed key, or the stored key
    /// while the connection is still the one it was saved for. Nothing is saved, nothing is cached.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser opener, TautulliSettings form, string? apiKey, CancellationToken cancellationToken)
    {
        apiKey = apiKey?.Trim();
        var db = services.GetRequiredService<HomePortDb>();
        var caller = await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (false, caller is null ? AdminError.NotAuthorized.Message : "Only admins can test the connection.");
        }

        if (ValidateUrl(form.Url) is { } invalid)
        {
            return (false, invalid.Message);
        }

        if (IntegrationServer.Create(TautulliSettings.First(form.Url), form.DisableCertCheck, form.UseCustomCertificate, TestTimeout) is not { } server)
        {
            return (false, "Enter the Tautulli URL first.");
        }

        if (KeepsKey(apiKey))
        {
            // The connection the key was saved for and the key itself from one snapshot, so a save in between can't
            // make this send a new key to the old address.
            var (saved, stored) = await TautulliConnection.ReadSavedAsync(services, cancellationToken);
            if (!MayKeepKey(saved, form) && !string.IsNullOrEmpty(stored))
            {
                return (false, ReenterKey);
            }

            apiKey = stored;
        }

        if (TautulliSettings.First(apiKey) is not { Length: > 0 } key)
        {
            return (false, "Enter the API key first (Tautulli: Settings, Web Interface, API).");
        }

        try
        {
            var stats = await TautulliFeed.FetchStatsAsync(services, new TautulliConnection(form, server, key), cancellationToken);
            if (stats.Outcome != TautulliOutcome.Ok)
            {
                return (false, "Tautulli answered, but not with its stats. Check the API key and that the API is enabled.");
            }

            var libraries = stats.Libraries!.Value.GetArrayLength();
            return (true, $"Connected. Tautulli has {libraries} librar{(libraries == 1 ? "y" : "ies")}.");
        }
        catch (Exception exception) when (TautulliFeed.IsTransport(exception) && !cancellationToken.IsCancellationRequested)
        {
            return (false, "Tautulli couldn't be reached. Check the URL and the certificate options.");
        }
    }

    internal static bool KeepsKey(string? apiKey) => SecretStore.KeepsStored(apiKey);

    /// <summary>
    /// The settings page's form from the stored settings. An imported URL may be Organizr's comma-separated list, which
    /// the page doesn't take; the form gets its first entry, the one HomePort uses (and the stored key is for), so saving
    /// or testing it unchanged works.
    /// </summary>
    internal static TautulliSettings FormOf(TautulliSettings stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        stored.Url = TautulliSettings.First(stored.Url);
        return stored;
    }

    /// <summary>
    /// What the page says when the stored URL is an imported list (<see cref="FormOf"/> shows its first address): HomePort
    /// only uses the first, and an admin's save keeps only it, so the rest isn't dropped unannounced. Null for one address.
    /// </summary>
    internal static string? OtherUrlsNote(string? storedUrl)
    {
        // Counted after the first position, which is the one in use even when it's empty (",http://t2" uses none of them).
        var others = (storedUrl ?? string.Empty).Split(',', StringSplitOptions.TrimEntries).Skip(1).Count(url => url.Length > 0);
        return others switch
        {
            <= 0 => null,
            1 => "The imported Tautulli URL listed one more server. HomePort only uses the first, shown here; when an admin saves, the other address is removed.",
            _ => $"The imported Tautulli URL listed {others} more servers. HomePort only uses the first, shown here; when an admin saves, the other addresses are removed.",
        };
    }

    /// <summary>Same normalized address and a certificate check at least as strict: where the stored key may go.</summary>
    internal static bool MayKeepKey(TautulliSettings saved, TautulliSettings next) =>
        string.Equals(Address(saved), Address(next), StringComparison.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    /// <summary>A comma list of section ids, cleaned up; null when an entry isn't a section id.</summary>
    internal static string? NormalizeSectionList(string? list)
    {
        var ids = (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return ids.All(id => SectionId().IsMatch(id)) ? string.Join(',', ids.Distinct(StringComparer.Ordinal)) : null;
    }

    private static string Address(TautulliSettings settings) =>
        settings.Server()?.BaseUri.AbsoluteUri ?? (settings.Url ?? string.Empty).Trim();

    private static AdminError? ValidateUrl(string? url)
    {
        var text = url?.Trim() ?? string.Empty;
        return text.Length > 2000 || text.Contains(',', StringComparison.Ordinal) || (text.Length > 0 && !IntegrationServer.TryNormalize(text, out _))
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, "Enter one Tautulli URL, an http or https address.")
            : null;
    }

    private static async Task<AdminError?> ValidateAsync(HomePortDb db, TautulliSettings form, bool isAdmin, CancellationToken cancellationToken)
    {
        if (isAdmin && ValidateUrl(form.Url) is { } invalid)
        {
            return invalid;
        }

        if (NormalizeSectionList(form.LibraryStatsExclude) is null)
        {
            return AdminError.Invalid("homepageTautulliLibraryStatsExclude");
        }

        if (NormalizeSectionList(form.ViewingStatsExclude) is null)
        {
            return AdminError.Invalid("homepageTautulliViewingStatsExclude");
        }

        if ((form.Header?.Length ?? 0) > 100)
        {
            return AdminError.Invalid("tautulliHeader");
        }

        if (form.RefreshMs is not (0 or (>= HomepageCards.MinRefreshMs and <= MaxRefreshMs)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");
        }

        int[] groups = [form.LibraryGroupId, form.ViewsGroupId, form.MiscGroupId];
        var known = await db.Groups.AsNoTracking().Select(group => group.Id).ToListAsync(cancellationToken);
        return groups.All(id => id is GroupLevels.AnySignedIn or GroupLevels.Guest || known.Contains(id)) ? null : AdminError.Invalid("Group");
    }

    /// <summary>The stored settings with what the caller may change taken from the form; the pass-through settings are kept.</summary>
    private static TautulliSettings Merge(TautulliSettings stored, TautulliSettings form, bool isAdmin)
    {
        var next = JsonSerializer.Deserialize<TautulliSettings>(JsonSerializer.Serialize(stored, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!;
        next.RefreshMs = form.RefreshMs;
        next.LibraryGroupId = form.LibraryGroupId;
        next.LibraryStatsExclude = NormalizeSectionList(form.LibraryStatsExclude)!;
        next.ViewsGroupId = form.ViewsGroupId;
        next.ViewingStatsExclude = NormalizeSectionList(form.ViewingStatsExclude)!;
        next.MiscGroupId = form.MiscGroupId;
        next.Libraries = form.Libraries;
        next.TopMovies = form.TopMovies;
        next.TopTv = form.TopTv;
        next.TopUsers = form.TopUsers;
        next.TopPlatforms = form.TopPlatforms;
        next.PopularMovies = form.PopularMovies;
        next.PopularTv = form.PopularTv;
        next.Header = (form.Header ?? string.Empty).Trim();
        next.HeaderToggle = form.HeaderToggle;
        next.FriendlyName = form.FriendlyName;
        if (isAdmin)
        {
            next.Url = (form.Url ?? string.Empty).Trim();
            next.DisableCertCheck = form.DisableCertCheck;
            next.UseCustomCertificate = form.UseCustomCertificate;
        }

        return next;
    }

    private static List<string> Changed(TautulliSettings before, TautulliSettings after)
    {
        var old = JsonSerializer.SerializeToNode(before, JsonSerializerOptions.Web)!.AsObject();
        var now = JsonSerializer.SerializeToNode(after, JsonSerializerOptions.Web)!.AsObject();
        return [.. now.Where(pair => !JsonNode.DeepEquals(pair.Value, old[pair.Key])).Select(pair => pair.Key)];
    }

    [GeneratedRegex("^[0-9]{1,12}\\z")]
    private static partial Regex SectionId();
}
