using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.QBittorrent;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.QBittorrent;

/// <summary>
/// What the qBittorrent settings page does, testable without a browser. The stored password is only ever sent to the
/// address it was saved for, with at least as strict a certificate check: changing the URL or weakening the check needs
/// the password typed again, so nobody can point HomePort somewhere else and collect it.
/// </summary>
internal static partial class QBittorrentAdmin
{
    /// <summary>Torrent fields offered for sorting (qBittorrent sorts by any field of its torrent objects).</summary>
    public static readonly IReadOnlyList<(string Field, string Label)> SortFields =
    [
        ("eta", "ETA"), ("name", "Name"), ("progress", "Progress"), ("state", "State"), ("size", "Size"), ("dlspeed", "Download speed"),
        ("upspeed", "Upload speed"), ("ratio", "Ratio"), ("added_on", "Date added"), ("completion_on", "Date completed"), ("category", "Category"),
        ("priority", "Queue position"), ("num_seeds", "Seeds"), ("num_leechs", "Peers"),
    ];

    public const string ReenterPassword = "Enter the password again when you change the URL or weaken the certificate check.";

    public const int MaxRefreshMs = HomepageRules.MaxRefreshSeconds * 1000;

    public const string OnlyAdminsTest = "Only admins can test the connection.";

    /// <summary>
    /// Validates and saves the form in one transaction as the caller is now (<see cref="AdminPage.ResolveCallerAsync"/>),
    /// with an audit entry. Admins save everything: the connection (URL, Web API version, username, certificate options)
    /// and the password (as <see cref="SecretStore.ApplyAsync"/> takes it: <c>***Secure***</c> or null keeps it, empty
    /// removes it). Co-admins only change the card options; where the password goes and the password itself stay as
    /// stored. The pass-through settings HomePort doesn't use yet are kept as they were.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(
        IServiceProvider services, CurrentUser opener, QBittorrentSettings submitted, string? password, CancellationToken cancellationToken)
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

            var isAdmin = caller.GroupId == GroupLevels.Admin;
            if (Validate(submitted, connection: isAdmin) is { } invalid)
            {
                return invalid;
            }

            var saved = await settings.GetAsync<QBittorrentSettings>(QBittorrentSettings.Section, cancellationToken);
            var next = Merge(saved, submitted, isAdmin);
            var passwordChanged = isAdmin && !KeepsPassword(password);
            if (isAdmin && !passwordChanged && !string.IsNullOrWhiteSpace(next.Url) && !MayKeepPassword(saved, next) &&
                await secrets.ExistsAsync(QBittorrentSettings.PasswordSecret, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterPassword);
            }

            await settings.SaveAsync(QBittorrentSettings.Section, next, cancellationToken);
            if (passwordChanged)
            {
                await secrets.ApplyAsync(QBittorrentSettings.PasswordSecret, password, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.update", passwordChanged ? "qBittorrent settings and password" : "qBittorrent settings");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Admin only, since it calls whatever URL is typed: tries <paramref name="form"/> (saved or not), signing in with a
    /// fresh session, and reads the list. The password is the one typed, or the stored one while the connection is still
    /// the saved one.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser opener, QBittorrentSettings form, string? password, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var caller = await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);
        if (caller is not { GroupId: GroupLevels.Admin })
        {
            return (false, caller is null ? AdminError.NotAuthorized.Message : OnlyAdminsTest);
        }

        if (Validate(form) is { } invalid)
        {
            return (false, invalid.Message);
        }

        if (string.IsNullOrWhiteSpace(form.Url))
        {
            return (false, "Enter the qBittorrent URL first.");
        }

        if (KeepsPassword(password))
        {
            // The connection the password was saved for and the password itself from one snapshot, so a save in between
            // can't make this send a new password to the old address.
            var secrets = services.GetRequiredService<SecretStore>();
            var (saved, stored, hasStored) = await SettingsSnapshot.ReadAsync(db, async () =>
            (
                await services.GetRequiredService<SettingsStore>().GetAsync<QBittorrentSettings>(QBittorrentSettings.Section, cancellationToken),
                await secrets.GetAsync(QBittorrentSettings.PasswordSecret, cancellationToken),
                await secrets.ExistsAsync(QBittorrentSettings.PasswordSecret, cancellationToken)
            ), cancellationToken);
            if (!MayKeepPassword(saved, form) && hasStored)
            {
                return (false, ReenterPassword);
            }

            password = stored;
        }

        try
        {
            using var sessions = new QBittorrentSessions(services.GetRequiredService<TimeProvider>());
            var result = await QBittorrentSource.LoadAsync(services, sessions, form, password, cancellationToken);
            return result.Outcome switch
            {
                QBittorrentOutcome.Ok => (true, $"Connected. qBittorrent has {result.Torrents.Count} torrent(s)."),
                QBittorrentOutcome.NoSession => (false, "qBittorrent didn't accept the username and password (or it banned HomePort's address after too many failed sign-ins)."),
                _ => (false, "Signed in, but qBittorrent didn't return its torrent list. Check the Web API version."),
            };
        }
        catch (Exception exception) when (QBittorrentCompat.IsTransport(exception) && !cancellationToken.IsCancellationRequested)
        {
            return (false, "qBittorrent couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary>The form's values; the connection (URL, Web API version, username) only when <paramref name="connection"/>, as only admins change it.</summary>
    internal static AdminError? Validate(QBittorrentSettings settings, bool connection = true)
    {
        var url = settings.Url?.Trim() ?? string.Empty;
        if (connection && (url.Length > 2000 || (url.Length > 0 && !IntegrationServer.TryNormalize(url, out _))))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The qBittorrent URL must be an http or https address.");
        }

        if (connection && settings.ApiVersion?.Trim() is not (QBittorrentSettings.LegacyApi or QBittorrentSettings.CurrentApi))
        {
            return AdminError.Invalid("Web API version");
        }

        if (!SortField().IsMatch(settings.SortOrder?.Trim() ?? string.Empty))
        {
            return AdminError.Invalid("Sort order");
        }

        if (connection && (settings.Username?.Length ?? 0) > 200)
        {
            return AdminError.Invalid("User name");
        }

        return settings.RefreshMs is 0 or (>= HomepageCards.MinRefreshMs and <= MaxRefreshMs)
            ? null
            : new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");
    }

    internal static bool KeepsPassword(string? password) => SecretStore.KeepsStored(password);

    /// <summary>The stored settings with what the caller may change taken from the form: co-admins only the card options.</summary>
    private static QBittorrentSettings Merge(QBittorrentSettings saved, QBittorrentSettings form, bool isAdmin) => new()
    {
        Url = isAdmin ? form.Url.Trim() : saved.Url,
        Username = isAdmin ? form.Username.Trim() : saved.Username,
        ApiVersion = isAdmin ? form.ApiVersion.Trim() : saved.ApiVersion,
        DisableCertCheck = isAdmin ? form.DisableCertCheck : saved.DisableCertCheck,
        UseCustomCertificate = isAdmin ? form.UseCustomCertificate : saved.UseCustomCertificate,
        HideSeeding = form.HideSeeding,
        HideCompleted = form.HideCompleted,
        SortOrder = form.SortOrder.Trim(),
        ReverseSorting = form.ReverseSorting,
        Combine = form.Combine,
        RefreshMs = form.RefreshMs,
        SocksEnabled = saved.SocksEnabled,
        SocksGroupId = saved.SocksGroupId,
    };

    /// <summary>Same normalized URL and a certificate check at least as strict: where the stored password may go.</summary>
    internal static bool MayKeepPassword(QBittorrentSettings saved, QBittorrentSettings next) =>
        string.Equals(Address(saved), Address(next), StringComparison.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    private static string Address(QBittorrentSettings settings) =>
        IntegrationServer.TryNormalize(settings.Url, out var uri) ? uri.ToString() : (settings.Url ?? string.Empty).Trim();

    [GeneratedRegex("^[A-Za-z_]{1,40}$")]
    private static partial Regex SortField();
}
