using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Pihole;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.Pihole;

/// <summary>What the Pi-hole settings page submits: the settings, and the password as typed (<c>***Secure***</c> = unchanged).</summary>
internal sealed record PiholeForm(PiholeSettings Settings, string? Token);

/// <summary>
/// The Pi-hole settings page's actions, testable without a browser. Each re-reads the caller first. Where HomePort
/// sends the password (the URLs and certificate options) and the password itself are admin-only; co-admins change how
/// the card looks. The stored password only goes where it went before, with at least as strict a certificate check:
/// changing the URLs or weakening the check needs it typed again.
/// </summary>
internal static class PiholeAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxTokenLength = 1024;

    public const string ReenterToken = "Enter the password again when you change the URL or weaken the certificate check.";

    /// <summary>The longest a settings page action may take altogether, so the page never stays busy.</summary>
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(45);

    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, PiholeForm form, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var error = await AdminWrite.RunAsync(db, async () =>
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

            var stored = await store.GetAsync<PiholeSettings>(PiholeSettings.Section, cancellationToken);
            var next = Effective(stored, form.Settings, isAdmin);
            if (isAdmin && ServerKeys.KeepsSome(form.Token))
            {
                var storedToken = await secrets.GetAsync(PiholeSettings.TokenSecret, cancellationToken);
                var (passwords, problem) = Filled(stored, next, form.Token!, storedToken, await secrets.VersionAsync(PiholeSettings.TokenSecret, cancellationToken));
                if (passwords is null)
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
                }

                form = form with { Token = passwords };
            }

            var tokenChanged = isAdmin && !KeepsToken(form.Token);
            if (!tokenChanged && PiholeSettings.Entries(next.Url).Count > 0 && !MayKeepToken(stored, next) &&
                await secrets.ExistsAsync(PiholeSettings.TokenSecret, cancellationToken))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterToken);
            }

            await store.SaveAsync(PiholeSettings.Section, next, cancellationToken);
            if (tokenChanged)
            {
                await secrets.ApplyAsync(PiholeSettings.TokenSecret, form.Token, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.update", tokenChanged ? "Pi-hole settings and password" : "Pi-hole settings");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is null)
        {
            // Committed: sessions of Pi-holes that are no longer configured are logged out.
            await PiholeSource.ReconcileAsync(services, cancellationToken);
        }

        return error;
    }

    /// <summary>
    /// Asks each Pi-hole with what the form says (a co-admin's form with the saved connection), each with a new
    /// session that's logged out again. The password is the one typed (admins), or the stored one while the
    /// connection is still the saved one.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser opener, PiholeForm form, CancellationToken cancellationToken)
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

        var (stored, storedToken) = await PiholeSource.ReadSavedAsync(services, cancellationToken);
        var settings = Effective(stored, form.Settings, isAdmin);
        if (isAdmin && ServerKeys.KeepsSome(form.Token))
        {
            var version = await services.GetRequiredService<SecretStore>().VersionAsync(PiholeSettings.TokenSecret, cancellationToken);
            var (passwords, problem) = Filled(stored, settings, form.Token!, storedToken, version);
            if (passwords is null)
            {
                return (false, problem);
            }

            form = form with { Token = passwords };
        }

        string? token;
        if (isAdmin && !KeepsToken(form.Token))
        {
            token = string.IsNullOrEmpty(form.Token) ? null : form.Token;
        }
        else if (storedToken is not null && !MayKeepToken(stored, settings))
        {
            return (false, ReenterToken);
        }
        else
        {
            token = storedToken;
        }

        if (PiholeSource.MissingSetting(settings) is not null)
        {
            return (false, "Enter the Pi-hole URL first.");
        }

        var results = await PiholeSource.LoadAsync(services, settings, token, fresh: true, cancellationToken);
        if (results is null)
        {
            return (false, UrlHelp);
        }

        if (results.FirstOrDefault(r => r.Result.Outcome != PiholeOutcome.Ok) is { } failed)
        {
            return (false, results.Count > 1 ? $"{failed.Name}: {PiholeSource.Describe(failed.Result.Outcome)}" : PiholeSource.Describe(failed.Result.Outcome));
        }

        var total = PiholeCard.Sum(results.Select(r => r.Result.Stats!.Total));
        var blocked = PiholeCard.Sum(results.Select(r => r.Result.Stats!.Blocked));
        return (true, $"Connected to {results.Count} Pi-hole(s): {PiholeCard.Count(total)} queries, {PiholeCard.Count(blocked)} blocked.");
    }

    private const string UrlHelp = "Enter each Pi-hole's http(s) address, for example http://pi.hole, at most four, separated by commas.";

    internal static AdminError? Validate(PiholeForm form, bool isAdmin)
    {
        var settings = form.Settings;
        if (isAdmin)
        {
            var url = settings.Url?.Trim() ?? string.Empty;
            if (url.Length > MaxUrlLength || (url.Length > 0 && new PiholeSettings { Url = url }.Servers() is null))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, UrlHelp);
            }

            if ((form.Token?.Length ?? 0) > MaxTokenLength)
            {
                return AdminError.Invalid("Password");
            }

            if (ServerKeys.Problem(url, form.Token) is { } unpaired)
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, unpaired);
            }
        }

        return settings.RefreshMs is 0 or (>= HomepageCards.MinRefreshMs and <= HomepageRules.MaxRefreshSeconds * 1000)
            ? null
            : new AdminError(StatusCodes.Status422UnprocessableEntity,
                $"Refresh every {HomepageCards.MinRefreshMs / 1000} to {HomepageRules.MaxRefreshSeconds} seconds, or 0 to load once.");
    }

    /// <summary>The stored settings with what the caller may change taken from the form.</summary>
    internal static PiholeSettings Effective(PiholeSettings stored, PiholeSettings form, bool isAdmin) => new()
    {
        Url = isAdmin ? string.Join(",", PiholeSettings.Entries(form.Url)) : stored.Url,
        DisableCertCheck = isAdmin ? form.DisableCertCheck : stored.DisableCertCheck,
        UseCustomCertificate = isAdmin ? form.UseCustomCertificate : stored.UseCustomCertificate,
        Combine = form.Combine,
        HeaderToggle = form.HeaderToggle,
        ShowTopBlocked = form.ShowTopBlocked,
        RefreshMs = form.RefreshMs,
    };

    /// <summary>The passwords with the kept ones filled in (<see cref="ServerKeys"/>), or null and why not.</summary>
    private static (string? Keys, string Problem) Filled(PiholeSettings saved, PiholeSettings next, string passwords, string? stored, string? version) =>
        ServerKeys.Fill(passwords, PiholeSettings.Entries(next.Url), saved.Url,
            ServerKeys.AtPlaces(saved.Url, PiholeSettings.Passwords(stored, PiholeSettings.Entries(saved.Url).Count)), version,
            CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate)), ReenterToken);

    internal static bool KeepsToken(string? token) => SecretStore.KeepsStored(token);

    /// <summary>The same Pi-holes in the same order (normalized URLs) and a certificate check at least as strict.</summary>
    internal static bool MayKeepToken(PiholeSettings saved, PiholeSettings next) =>
        Addresses(saved).SequenceEqual(Addresses(next), StringComparer.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    private static IEnumerable<string> Addresses(PiholeSettings settings) =>
        PiholeSettings.Entries(settings.Url).Select(entry => IntegrationServer.TryNormalize(entry, out var uri) ? uri.AbsoluteUri : entry);
}
