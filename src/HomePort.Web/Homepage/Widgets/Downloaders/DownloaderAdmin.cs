using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Deluge;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Nzbget;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.Transmission;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.Downloaders;

/// <summary>
/// What a download client's settings page does, testable without a browser. Where HomePort sends the credential (the
/// URL, the username, the certificate options) and the credential itself are for Admins; Co-Admins change how the card
/// looks. The stored credential is only ever sent to the address it was saved for, with at least as strict a
/// certificate check: changing the URL or weakening the check needs it typed again.
/// </summary>
internal static class DownloaderAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxUsernameLength = 200;

    public const int MaxRefreshMs = HomepageRules.MaxRefreshSeconds * 1000;

    /// <summary>The longest a test may take, all calls together, so the page never waits on a stalled app for long.</summary>
    public static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    public const string AdminsOnly = "Only admins can change the connection or test it.";

    public static string ReenterSecret(DownloaderApp app) =>
        $"Enter the {app.SecretLabel.ToLowerInvariant()} again when you change the URL or weaken the certificate check.";

    /// <summary>
    /// Validates and saves the form for the caller as they are now (run it inside <see cref="AdminWrite.RunAsync"/>).
    /// <paramref name="secret"/> is as <see cref="SecretStore.ApplyAsync"/> takes it: <c>***Secure***</c> or null keeps
    /// it, empty removes it. Settings the page doesn't show (Organizr's pass-through) are kept as they were.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, DownloaderApp app, CurrentUser caller, DownloaderSettings form, string? secret, CancellationToken cancellationToken)
    {
        if (Validate(app, form, connection: caller.GroupId == GroupLevels.Admin) is { } invalid)
        {
            return invalid;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var stored = await app.ReadSettings(store, cancellationToken);
        var isAdmin = caller.GroupId == GroupLevels.Admin;
        var secretChanged = isAdmin && !KeepsSecret(secret);
        if (isAdmin)
        {
            if (!secretChanged && !string.IsNullOrWhiteSpace(form.Url) && !MayKeepSecret(stored, form) &&
                await secrets.ExistsAsync(app.SecretName, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterSecret(app));
            }

            stored.Url = form.Url?.Trim() ?? string.Empty;
            stored.DisableCertCheck = form.DisableCertCheck;
            stored.UseCustomCertificate = form.UseCustomCertificate;
            SetUsername(stored, Username(form)?.Trim());
        }

        stored.Combine = form.Combine;
        stored.RefreshMs = form.RefreshMs;
        if (stored is TorrentClientSettings torrent && form is TorrentClientSettings options)
        {
            torrent.HideSeeding = options.HideSeeding;
            torrent.HideCompleted = options.HideCompleted;
        }

        if (stored is DelugeSettings deluge && form is DelugeSettings delugeOptions)
        {
            deluge.HideStatus = delugeOptions.HideStatus;
        }

        // Declared as object so the app's own class (and all its properties) is what gets written.
        await store.SaveAsync<object>(app.Section, stored, cancellationToken);
        if (secretChanged)
        {
            await secrets.ApplyAsync(app.SecretName, secret, cancellationToken);
        }

        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update",
            secretChanged ? $"{app.Title} settings and {app.SecretLabel.ToLowerInvariant()}" : $"{app.Title} settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Admins only: tries <paramref name="form"/> (saved or not), signing in afresh, and says how it went. The credential
    /// is the one typed, or the stored one while the connection is still the saved one. Never includes exception text.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, DownloaderApp app, CurrentUser opener, DownloaderSettings form, string? secret, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var caller = await AdminPage.ResolveCallerAsync(db, opener, time.GetUtcNow().UtcDateTime, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (false, caller is null ? AdminError.NotAuthorized.Message : AdminsOnly);
        }

        if (Validate(app, form) is { } invalid)
        {
            return (false, invalid.Message);
        }

        if (string.IsNullOrWhiteSpace(form.Url))
        {
            return (false, $"Enter the {app.Title} URL first.");
        }

        if (KeepsSecret(secret))
        {
            // The connection the credential was saved for and the credential itself from one snapshot, so a save in
            // between can't make this send a new credential to the old address.
            var secrets = services.GetRequiredService<SecretStore>();
            var (saved, stored, hasStored) = await SettingsSnapshot.ReadAsync(db, async () =>
            (
                await app.ReadSettings(services.GetRequiredService<SettingsStore>(), cancellationToken),
                await secrets.GetAsync(app.SecretName, cancellationToken),
                await secrets.ExistsAsync(app.SecretName, cancellationToken)
            ), cancellationToken);
            if (!MayKeepSecret(saved, form) && hasStored)
            {
                return (false, ReenterSecret(app));
            }

            secret = stored;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TestTimeout);
        try
        {
            var sessions = new DownloaderSessions(time);
            var queue = await app.Load(services, sessions, form, secret, timeout.Token);
            return queue.Outcome switch
            {
                DownloaderOutcome.Ok => (true, $"Connected. {app.Title} has {queue.Queue.Count} {app.ItemNoun}(s) in its queue."),
                DownloaderOutcome.Refused => (false, $"{app.Title} didn't accept the {app.Credentials}."),
                DownloaderOutcome.Disconnected => (false, DownloaderView.Problem(app, queue.Outcome)),
                _ => (false, $"{app.Title} answered, but not with its queue. Check the URL."),
            };
        }
        catch (Exception exception) when ((DownloaderSource.IsTransport(exception) || (exception is OperationCanceledException && timeout.IsCancellationRequested)) &&
                                          !cancellationToken.IsCancellationRequested)
        {
            return (false, timeout.IsCancellationRequested
                ? $"{app.Title} didn't answer in time. Check the URL and try again."
                : $"{app.Title} couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary>
    /// The settings page's form from the stored settings. An imported SABnzbd URL may be Organizr's comma-separated list,
    /// which the page doesn't take; the form gets its first entry, the one the client uses (and the stored key is for),
    /// so saving or testing it unchanged works.
    /// </summary>
    internal static DownloaderSettings FormOf(DownloaderSettings stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        if (stored is SabnzbdSettings)
        {
            stored.Url = SabnzbdSettings.FirstEntry(stored.Url);
        }

        return stored;
    }

    internal static AdminError? Validate(DownloaderApp app, DownloaderSettings settings, bool connection = true)
    {
        var url = settings.Url?.Trim() ?? string.Empty;
        if (connection && (url.Length > MaxUrlLength || url.Contains(',', StringComparison.Ordinal) || (url.Length > 0 && !IntegrationServer.TryNormalize(url, out _))))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"The {app.Title} URL must be one http or https address.");
        }

        if (connection && (Username(settings)?.Length ?? 0) > MaxUsernameLength)
        {
            return AdminError.Invalid("Username");
        }

        return settings.RefreshMs is 0 or (>= HomepageCards.MinRefreshMs and <= MaxRefreshMs)
            ? null
            : new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");
    }

    /// <summary>The username of the apps that have one (NZBGet, Transmission), else null.</summary>
    internal static string? Username(DownloaderSettings settings) => settings switch
    {
        NzbgetSettings nzbget => nzbget.Username,
        TransmissionSettings transmission => transmission.Username,
        _ => null,
    };

    internal static void SetUsername(DownloaderSettings settings, string? username)
    {
        switch (settings)
        {
            case NzbgetSettings nzbget:
                nzbget.Username = username ?? string.Empty;
                break;
            case TransmissionSettings transmission:
                transmission.Username = username ?? string.Empty;
                break;
        }
    }

    internal static bool KeepsSecret(string? secret) => secret is null || secret == SecretStore.Masked;

    /// <summary>Same address and a certificate check at least as strict: where the stored credential may go.</summary>
    internal static bool MayKeepSecret(DownloaderSettings saved, DownloaderSettings next) =>
        string.Equals(Address(saved), Address(next), StringComparison.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    /// <summary>The address the client actually sends to (SABnzbd: the first entry of a list), else the URL as typed.</summary>
    private static string Address(DownloaderSettings settings) =>
        settings.Server()?.BaseUri.ToString() ?? (settings.Url ?? string.Empty).Trim();
}
