using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Indexers;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Indexers;

/// <summary>
/// What the Jackett and Prowlarr settings pages do, testable without a browser. Everything on them is an admin's: the
/// URL, API key and certificate options (as in the config API), and the switch that lets results be sent on, since that
/// makes the app download. The stored key only goes to the address it was saved for, with at least as strict a
/// certificate check: changing either needs the key typed again.
/// </summary>
internal static class IndexerAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxApiKeyLength = 500;

    public const string AdminsOnly = "Only admins can change these settings.";

    public const string ReenterApiKey = "Enter the API key again when you change the URL or weaken the certificate check.";

    /// <summary>Saves the settings and the API key (<c>***Secure***</c> or null keeps it, empty removes it), and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, IndexerApp app, CurrentUser caller, IndexerSettings submitted, string? apiKey, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminsOnly);
        }

        var settings = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var stored = await settings.GetAsync<IndexerSettings>(app.Section, cancellationToken);
        var (next, key) = Normalized(submitted, apiKey);
        // The refresh interval is set at the top of the page (WidgetPlacement), on its own; this form never changes it.
        next.RefreshMs = stored.RefreshMs;
        if (Validate(app, next, key) is { } invalid)
        {
            return invalid;
        }

        if (SecretStore.KeepsStored(key) && !MayKeepApiKey(stored, next) && await secrets.ExistsAsync(app.ApiKeySecret, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterApiKey);
        }

        await settings.SaveAsync(app.Section, next, cancellationToken);
        await secrets.ApplyAsync(app.ApiKeySecret, key, cancellationToken);
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update",
            SecretStore.KeepsStored(key) ? $"{app.Title} settings" : $"{app.Title} settings and API key");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Tries the form (saved or not) with one uncached call. The key is the one typed, or the stored one while the
    /// connection is still the saved one. Never throws; the message names the kind of failure only.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, IndexerApp app, CurrentUser caller, IndexerSettings form, string? apiKey, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return (false, AdminsOnly);
        }

        try
        {
            var (stored, storedKey) = await IndexerSource.ReadSavedAsync(services, app, cancellationToken);
            var (next, key) = Normalized(form, apiKey);
            if (Validate(app, next, key) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (next.Server() is not { } server)
            {
                return (false, $"Enter {app.Title}'s URL first.");
            }

            if (SecretStore.KeepsStored(key))
            {
                if (!MayKeepApiKey(stored, next) && storedKey is not null)
                {
                    return (false, ReenterApiKey);
                }

                key = storedKey;
            }

            if (string.IsNullOrEmpty(key))
            {
                return (false, $"Enter {app.Title}'s API key first.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var (outcome, indexers) = await ProbeAsync(services, app, server, key, timeout.Token);
            return outcome switch
            {
                UpstreamOutcome.Ok => (true, $"Connected. {app.Title} has {indexers} indexer(s) set up."),
                UpstreamOutcome.Refused => (false, $"{app.Title} didn't accept the API key."),
                _ => (false, $"{app.Title} answered, but not with its indexers. Check the URL."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL (Jackett's even the key); it's never shown.
            return (false, $"{app.Title} couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary>
    /// One uncached call that needs the API key: Jackett's indexer list, or Prowlarr's indexers. Throws when the app
    /// can't be reached or doesn't answer in time.
    /// </summary>
    public static async Task<(UpstreamOutcome Outcome, int Indexers)> ProbeAsync(IServiceProvider services, IndexerApp app, IntegrationServer server, string apiKey, CancellationToken cancellationToken)
    {
        if (!IndexerSource.IsUsableKey(apiKey))
        {
            return (UpstreamOutcome.Refused, 0);
        }

        if (app == IndexerApp.Jackett)
        {
            var answer = await IndexerSource.Jackett(services, server).GetIndexersAsync(apiKey, cancellationToken);
            return answer.Indexers is { } list ? (UpstreamOutcome.Ok, list.Count) : (Upstream.Failure(answer.Status), 0);
        }

        var since = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime.AddDays(-1);
        var overview = await IndexerSource.Prowlarr(services, server).GetOverviewAsync(apiKey, since, cancellationToken);
        return overview.Indexers is { } indexers ? (UpstreamOutcome.Ok, indexers.Count) : (Upstream.Failure(overview.Status), 0);
    }

    internal static (IndexerSettings Settings, string? ApiKey) Normalized(IndexerSettings submitted, string? apiKey) => (new IndexerSettings
    {
        Url = submitted.Url?.Trim() ?? string.Empty,
        DisableCertCheck = submitted.DisableCertCheck,
        UseCustomCertificate = submitted.UseCustomCertificate,
        BlackholeDownload = submitted.BlackholeDownload,
    }, apiKey?.Trim());

    internal static AdminError? Validate(IndexerApp app, IndexerSettings settings, string? apiKey)
    {
        if (settings.Url.Length > MaxUrlLength || (settings.Url.Length > 0 && !IntegrationServer.TryNormalize(settings.Url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"The {app.Title} URL must be an http or https address.");
        }

        return (apiKey?.Length ?? 0) > MaxApiKeyLength ? AdminError.Invalid("API key") : null;
    }

    /// <summary>Same normalized URL and a certificate check at least as strict: where the stored key may go.</summary>
    internal static bool MayKeepApiKey(IndexerSettings saved, IndexerSettings next) =>
        Upstream.SameAddress(saved.Url, next.Url) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));
}
