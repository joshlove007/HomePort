using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations.Emby;
using HomePort.Integrations.MediaServer;
using HomePort.Integrations.Plex;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// The Jellyfin and Emby settings pages' actions, testable without a browser. Each re-reads the caller (active
/// session, not locked, still a co-admin) in its own scope first. Co-admins may change the blocks and their groups;
/// where the API key goes (Emby's URL and certificate options), the key, the tab, the link and the library account
/// are admin-only. A stored key only follows a URL change or a weaker certificate check when it's typed again.
/// </summary>
internal static class MediaServerAdmin
{
    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The longest a settings page action may take altogether (database reads included), so the page never stays busy.</summary>
    public static readonly TimeSpan PageTimeout = TestTimeout + TimeSpan.FromSeconds(5);

    public const string ReenterKey = "Enter the API key again when you change the URL or weaken the certificate check.";

    public const string FailedMessage = "Something went wrong. Reload the page and try again.";

    private const int MaxTabName = 100, MaxLibraryUser = 200, MaxLink = 1000;

    /// <summary>
    /// Validates and saves the settings and (Emby, admins) the API key as <see cref="SecretStore.ApplyAsync"/> takes it
    /// (<c>***Secure***</c> or null keeps it, empty removes it), in one transaction; records which settings changed.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(
        IServiceProvider services, CurrentUser opener, MediaServerApp app, MediaServerWidgetSettings form, string? apiKey, CancellationToken cancellationToken)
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
            var stored = await app.ReadSettingsAsync(store, cancellationToken);
            if (await ValidateAsync(db, app, stored, form, isAdmin, cancellationToken) is { } error)
            {
                return error;
            }

            var next = Merge(stored, form, isAdmin);
            var keySecret = isAdmin ? app.ApiKeySecret : null;
            if (keySecret is not null && KeepsKey(apiKey) && !MayKeepKey(app, stored, next) && await secrets.ExistsAsync(keySecret, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterKey);
            }

            var changed = Changed(stored, next);
            await app.SaveSettingsAsync(store, next, cancellationToken);
            if (keySecret is not null)
            {
                if (!KeepsKey(apiKey))
                {
                    changed.Add("apiKey");
                }

                await secrets.ApplyAsync(keySecret, apiKey?.Trim(), cancellationToken);
            }

            AdminAudit.Add(db, caller, time, $"homepage.{app.Type}.update",
                changed.Count > 0 ? $"{app.Title} settings: {string.Join(", ", changed)}" : $"{app.Title} settings: no changes");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Tries the connection: for Emby the URL and certificate options as typed (admins only) with the typed key, or the
    /// stored one while the connection is still the one it was saved for; for Jellyfin the single sign-on connection.
    /// Reads the server's name and finds the library account typed. Nothing is saved; failures are fixed messages.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser opener, MediaServerApp app, MediaServerWidgetSettings typed, string? typedKey, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var caller = await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);
        if (caller is null)
        {
            return (false, AdminError.NotAuthorized.Message);
        }

        MediaConnection connection;
        if (app.ConnectionOf(typed) is { } typedConnection)
        {
            if (caller.GroupId != GroupLevels.Admin)
            {
                return (false, "Only admins can test the connection.");
            }

            var key = typedKey?.Trim();
            if (KeepsKey(typedKey))
            {
                // The connection the key was saved for and the key itself from one snapshot, so a save in between can't
                // make this send a new key to the old address.
                var (saved, stored) = await SettingsSnapshot.ReadAsync(db, async () =>
                (
                    await app.ReadSettingsAsync(services.GetRequiredService<SettingsStore>(), cancellationToken),
                    await services.GetRequiredService<SecretStore>().GetAsync(app.ApiKeySecret!, cancellationToken)
                ), cancellationToken);
                if (!string.IsNullOrEmpty(stored) && !MayKeepKey(app, saved, typed))
                {
                    return (false, ReenterKey);
                }

                key = stored;
            }

            connection = typedConnection with { ApiKey = key };
        }
        else
        {
            // The URL and the key from one snapshot, so a save in between can't send a new key to the old address.
            connection = await SettingsSnapshot.ReadAsync(db, () => app.ReadConnectionAsync(services, cancellationToken), cancellationToken);
        }

        var shared = await services.GetRequiredService<SettingsStore>().GetAsync<PlexSettings>(PlexSettings.Section, cancellationToken);
        var (_, ok, message) = await CheckAsync(services, app, typed, connection, shared, cancellationToken);
        return (ok, message);
    }

    /// <summary>
    /// <c>POST /api/v2/test/jellyfin</c> and <c>/test/emby</c>: the same check with the saved settings, connection and
    /// key, which co-admins may run since they can't change where the key goes. A null outcome: no URL or key.
    /// </summary>
    public static async Task<(UpstreamOutcome? Outcome, bool Ok, string Message)> TestSavedAsync(IServiceProvider services, MediaServerApp app, CancellationToken cancellationToken)
    {
        var saved = await app.ReadAsync(services, cancellationToken);
        return await CheckAsync(services, app, saved.Settings, saved.Connection, saved.Shared, cancellationToken);
    }

    /// <summary>Reads the server's name and finds the library account; Ok only when both worked. Messages never hold an exception's text.</summary>
    private static async Task<(UpstreamOutcome? Outcome, bool Ok, string Message)> CheckAsync(
        IServiceProvider services, MediaServerApp app, MediaServerWidgetSettings settings, MediaConnection connection, PlexSettings shared, CancellationToken cancellationToken)
    {
        if (connection.BaseUri is null)
        {
            return (null, false, app.ConnectionOf(settings) is null ? $"Set the {app.Title} URL on the single sign-on page first." : $"Enter the {app.Title} URL first.");
        }

        if (string.IsNullOrEmpty(connection.ApiKey))
        {
            return (null, false, app.ConnectionOf(settings) is null ? $"Set the {app.Title} API key on the single sign-on page first." : "Enter the API key first.");
        }

        try
        {
            var source = MediaSource.Open(app, services, settings, connection, shared, TestTimeout);
            var info = await source.Client.GetSystemInfoAsync(source.Auth, cancellationToken);
            var account = MediaLibraryAccess.Choose(await source.Client.GetUsersAsync(source.Auth, cancellationToken), settings.LibraryUser);
            var server = $"{Short(info.ServerName)} ({app.Title} {Short(info.Version)})";
            return account is null
                ? (UpstreamOutcome.Ok, false, settings.LibraryUser.Trim().Length > 0
                    ? $"Connected to {server}, but it has no enabled account with that name."
                    : $"Connected to {server}, but it has no enabled administrator to show the libraries of. Choose an account.")
                : (UpstreamOutcome.Ok, true, $"Connected to {server}. The homepage shows what {Short(account.Name)} can see.");
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return (UpstreamOutcome.Refused, false, $"{app.Title} refused the API key.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Never the exception's text: it can hold the URL.
            return exception is HttpRequestException { StatusCode: { } status }
                ? (UpstreamOutcome.BadAnswer, false, $"{app.Title} answered {(int)status}.")
                : (Upstream.OutcomeOf(exception), false, $"Couldn't connect to {app.Title}. Check the URL and the certificate options.");
        }
    }

    /// <summary>
    /// Whether the typed key leaves the stored one as it is: null or <c>***Secure***</c>, spaces around it ignored, as
    /// the key is trimmed before <see cref="SecretStore.ApplyAsync"/> gets it.
    /// </summary>
    internal static bool KeepsKey(string? key) => SecretStore.KeepsStored(key);

    /// <summary>Same address and a certificate check at least as strict: where the stored key may go.</summary>
    internal static bool MayKeepKey(MediaServerApp app, MediaServerWidgetSettings saved, MediaServerWidgetSettings next) =>
        app.ConnectionOf(saved) is not { } before || app.ConnectionOf(next) is not { } after ||
        (string.Equals(before.BaseUri?.AbsoluteUri, after.BaseUri?.AbsoluteUri, StringComparison.Ordinal) &&
         !CertificateCheck.Weakens((before.DisableCertCheck, before.UseCustomCertificate), (after.DisableCertCheck, after.UseCustomCertificate)));

    private static async Task<AdminError?> ValidateAsync(
        HomePortDb db, MediaServerApp app, MediaServerWidgetSettings stored, MediaServerWidgetSettings form, bool isAdmin, CancellationToken cancellationToken)
    {
        if (isAdmin)
        {
            if (form is EmbySettings emby && emby.Url.Trim().Length > 0 && app.ConnectionOf(emby)?.BaseUri is null)
            {
                return AdminError.Invalid(app.UrlKey);
            }

            if (form.TabUrl.Trim().Length > 0 && MediaItems.TabBase(form.TabUrl) is null)
            {
                return AdminError.Invalid(app.TabUrlKey);
            }

            // An imported template that never worked (Organizr's own default) may stay; only a new one has to.
            var link = form.Link.Trim();
            if (link != stored.Link.Trim() && link.Length > 0 && (link.Length > MaxLink || !WorkingLink(link)))
            {
                return AdminError.Invalid(app.LinkKey);
            }

            if (form.TabName.Trim().Length > MaxTabName)
            {
                return AdminError.Invalid($"{app.Title} tab name");
            }

            if (form.LibraryUser.Trim().Length > MaxLibraryUser)
            {
                return AdminError.Invalid("Library account");
            }
        }

        var known = await db.Groups.AsNoTracking().Select(group => group.Id).ToListAsync(cancellationToken);
        return new[] { form.StreamsGroupId, form.RecentGroupId }.All(id => id == GroupLevels.AnySignedIn || known.Contains(id))
            ? null
            : AdminError.Invalid("Group");
    }

    /// <summary>Whether a link template gives an http(s) URL once its placeholders are filled in.</summary>
    private static bool WorkingLink(string template) =>
        Uri.TryCreate(template.Replace("{id}", "0", StringComparison.Ordinal).Replace("{serverId}", "0", StringComparison.Ordinal), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>The stored settings with what the caller may change taken from the form.</summary>
    private static MediaServerWidgetSettings Merge(MediaServerWidgetSettings stored, MediaServerWidgetSettings form, bool isAdmin)
    {
        var type = stored.GetType();
        var next = (MediaServerWidgetSettings)JsonSerializer.Deserialize(JsonSerializer.Serialize(stored, type, JsonSerializerOptions.Web), type, JsonSerializerOptions.Web)!;
        next.Streams = form.Streams;
        next.StreamsGroupId = form.StreamsGroupId;
        next.Recent = form.Recent;
        next.RecentGroupId = form.RecentGroupId;
        if (isAdmin)
        {
            next.TabUrl = form.TabUrl.Trim();
            next.TabName = form.TabName.Trim();
            next.Link = form.Link.Trim();
            next.LibraryUser = form.LibraryUser.Trim();
            if (next is EmbySettings emby && form is EmbySettings typed)
            {
                emby.Url = typed.Url.Trim();
                emby.DisableCertCheck = typed.DisableCertCheck;
                emby.UseCustomCertificate = typed.UseCustomCertificate;
            }
        }

        return next;
    }

    private static List<string> Changed(MediaServerWidgetSettings before, MediaServerWidgetSettings after)
    {
        var old = JsonSerializer.SerializeToNode(before, before.GetType(), JsonSerializerOptions.Web)!.AsObject();
        var now = JsonSerializer.SerializeToNode(after, after.GetType(), JsonSerializerOptions.Web)!.AsObject();
        return [.. now.Where(pair => !JsonNode.DeepEquals(pair.Value, old[pair.Key])).Select(pair => pair.Key)];
    }

    /// <summary>A name the server sent, shortened for a message.</summary>
    private static string Short(string? text) => string.IsNullOrWhiteSpace(text) ? "?" : text.Trim().Length > 80 ? text.Trim()[..80] + "..." : text.Trim();
}
