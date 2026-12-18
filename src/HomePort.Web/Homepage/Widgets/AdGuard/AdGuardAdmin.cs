using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.AdGuard;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.AdGuard;

/// <summary>What the AdGuard Home settings page submits: the settings, and the password as typed (<c>***Secure***</c> = unchanged).</summary>
internal sealed record AdGuardForm(AdGuardSettings Settings, string? Password);

/// <summary>
/// The AdGuard Home settings page's actions, testable without a browser. Each re-reads the caller first. Where HomePort
/// sends the password (the URL and certificate options), the user name and the password are admin-only; co-admins
/// change what the card shows. The stored password only goes where it went before, with at least as strict a
/// certificate check: changing the URL or weakening the check needs it typed again.
/// </summary>
internal static class AdGuardAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxUsernameLength = 200;

    public const int MaxPasswordLength = 1024;

    public const string ReenterPassword = "Enter the password again when you change the URL or weaken the certificate check.";

    /// <summary>The longest a settings page action may take altogether, so the page never stays busy.</summary>
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(45);

    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, AdGuardForm form, CancellationToken cancellationToken)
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
            if (Validate(form, isAdmin) is { } invalid)
            {
                return invalid;
            }

            var stored = await store.GetAsync<AdGuardSettings>(AdGuardSettings.Section, cancellationToken);
            var next = Effective(stored, form.Settings, isAdmin);
            var passwordChanged = isAdmin && !KeepsPassword(form.Password);
            if (!passwordChanged && !string.IsNullOrWhiteSpace(next.Url) && !MayKeepPassword(stored, next) &&
                await secrets.ExistsAsync(AdGuardSettings.PasswordSecret, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterPassword);
            }

            await store.SaveAsync(AdGuardSettings.Section, next, cancellationToken);
            if (passwordChanged)
            {
                await secrets.ApplyAsync(AdGuardSettings.PasswordSecret, form.Password, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.update", passwordChanged ? "AdGuard Home settings and password" : "AdGuard Home settings");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Asks AdGuard Home with what the form says (a co-admin's form with the saved connection), not cached. The
    /// password is the one typed (admins), or the stored one while the connection is still the saved one.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser opener, AdGuardForm form, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        if (await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken) is not { } caller)
        {
            return (false, AdminError.NotAuthorized.Message);
        }

        var isAdmin = caller.GroupId == GroupLevels.Admin;
        if (Validate(form, isAdmin) is { } invalid)
        {
            return (false, invalid.Message);
        }

        var (stored, storedPassword) = await AdGuardSource.ReadSavedAsync(services, cancellationToken);
        var settings = Effective(stored, form.Settings, isAdmin);
        string? password;
        if (isAdmin && !KeepsPassword(form.Password))
        {
            password = form.Password;
        }
        else if (storedPassword is not null && !MayKeepPassword(stored, settings))
        {
            return (false, ReenterPassword);
        }
        else
        {
            password = storedPassword;
        }

        if (AdGuardSource.MissingSetting(settings) is not null)
        {
            return (false, "Enter the AdGuard Home URL first.");
        }

        var result = await AdGuardSource.LoadAsync(services, settings, password, fresh: true, cancellationToken);
        if (result is not { Outcome: AdGuardOutcome.Ok, Stats: { } stats })
        {
            return (false, result is null ? UrlHelp : AdGuardSource.Describe(result.Outcome));
        }

        var filtering = stats.FilteringEnabled == false ? " Filtering is off." : string.Empty;
        return (true, $"Connected. AdGuard Home answered {AdGuardCard.Count(stats.Queries)} queries and blocked {AdGuardCard.Count(stats.BlockedFiltering)}.{filtering}");
    }

    private const string UrlHelp = "Enter AdGuard Home's http(s) address, for example http://adguard.lan:3000.";

    internal static AdminError? Validate(AdGuardForm form, bool isAdmin)
    {
        var settings = form.Settings;
        if (isAdmin)
        {
            var url = settings.Url?.Trim() ?? string.Empty;
            if (url.Length > MaxUrlLength || (url.Length > 0 && !IntegrationServer.TryNormalize(url, out _)))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, UrlHelp);
            }

            // Basic authentication can't carry a colon in the user name.
            if ((settings.Username?.Length ?? 0) > MaxUsernameLength || (settings.Username?.Contains(':', StringComparison.Ordinal) ?? false))
            {
                return AdminError.Invalid("Username");
            }

            if ((form.Password?.Length ?? 0) > MaxPasswordLength)
            {
                return AdminError.Invalid("Password");
            }
        }

        return settings.RefreshMs is 0 or (>= HomepageCards.MinRefreshMs and <= HomepageRules.MaxRefreshSeconds * 1000)
            ? null
            : new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");
    }

    /// <summary>The stored settings with what the caller may change taken from the form.</summary>
    internal static AdGuardSettings Effective(AdGuardSettings stored, AdGuardSettings form, bool isAdmin) => new()
    {
        Url = isAdmin ? (form.Url ?? string.Empty).Trim() : stored.Url,
        Username = isAdmin ? (form.Username ?? string.Empty).Trim() : stored.Username,
        DisableCertCheck = isAdmin ? form.DisableCertCheck : stored.DisableCertCheck,
        UseCustomCertificate = isAdmin ? form.UseCustomCertificate : stored.UseCustomCertificate,
        Combine = stored.Combine,
        QueriesToggle = form.QueriesToggle,
        QueriesBlockedToggle = form.QueriesBlockedToggle,
        PercentToggle = form.PercentToggle,
        ProcessingToggle = form.ProcessingToggle,
        DomainListToggle = form.DomainListToggle,
        HeaderToggle = form.HeaderToggle,
        RefreshMs = form.RefreshMs,
    };

    internal static bool KeepsPassword(string? password) => password is null || password == SecretStore.Masked;

    /// <summary>The same normalized URL and a certificate check at least as strict: where the stored password may go.</summary>
    internal static bool MayKeepPassword(AdGuardSettings saved, AdGuardSettings next) =>
        string.Equals(Address(saved), Address(next), StringComparison.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    private static string Address(AdGuardSettings settings) =>
        IntegrationServer.TryNormalize(settings.Url, out var uri) ? uri.AbsoluteUri : (settings.Url ?? string.Empty).Trim();
}
