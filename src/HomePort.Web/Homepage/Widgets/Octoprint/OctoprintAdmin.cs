using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.OctoPrint;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Octoprint;

/// <summary>
/// What the OctoPrint settings page does, testable without a browser. The URL, the API key and the certificate options
/// are an admin's (as in the config API); co-admins change how the card looks. The stored key only goes to the address
/// it was saved for, with at least as strict a certificate check: changing either needs the key typed again.
/// </summary>
internal static class OctoprintAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxHeaderLength = 100;

    public const int MaxApiKeyLength = 500;

    public const string ReenterApiKey = "Enter the API key again when you change the URL or weaken the certificate check.";

    /// <summary>Saves the settings and the API key (<c>***Secure***</c> or null keeps it, empty removes it), and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, SecretStore secrets, TimeProvider time, CurrentUser caller, OctoPrintSettings submitted, string? apiKey,
        CancellationToken cancellationToken)
    {
        var stored = await settings.GetAsync<OctoPrintSettings>(OctoPrintSettings.Section, cancellationToken);
        var (next, key) = Effective(submitted, apiKey, stored, caller);
        if (Validate(next, key) is { } invalid)
        {
            return invalid;
        }

        if (SecretStore.KeepsStored(key) && !MayKeepApiKey(stored, next) && await secrets.ExistsAsync(OctoPrintSettings.ApiKeySecret, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterApiKey);
        }

        await settings.SaveAsync(OctoPrintSettings.Section, next, cancellationToken);
        await secrets.ApplyAsync(OctoPrintSettings.ApiKeySecret, key, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", SecretStore.KeepsStored(key) ? "OctoPrint settings" : "OctoPrint settings and API key");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Tries the form (saved or not) with one uncached call. The key is the one typed, or the stored one while the
    /// connection is still the saved one. Never throws; the message names the kind of failure only.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser caller, OctoPrintSettings form, string? apiKey, CancellationToken cancellationToken)
    {
        try
        {
            var (stored, storedKey) = await OctoprintFeed.ReadSavedAsync(services, cancellationToken);
            var (next, key) = Effective(form, apiKey, stored, caller);
            if (Validate(next, key) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (next.Server() is not { } server)
            {
                return (false, "Enter OctoPrint's URL first.");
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
                return (false, "Enter OctoPrint's API key first.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await OctoprintFeed.FetchAsync(services.GetRequiredService<IntegrationClients>(), server, key, timeout.Token);
            return reading switch
            {
                { Outcome: UpstreamOutcome.Ok, Status: { } status } => (true, status.Printer is null
                    ? $"Connected. OctoPrint says: {status.State} (no printer connected)."
                    : $"Connected. OctoPrint says: {status.State}."),
                { Outcome: UpstreamOutcome.Refused } => (false, "OctoPrint didn't accept the API key."),
                _ => (false, "OctoPrint answered, but not with its job. Check the URL."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, "OctoPrint couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary><paramref name="submitted"/>, with the stored URL, certificate options and key unless the caller is an admin.</summary>
    internal static (OctoPrintSettings Settings, string? ApiKey) Effective(OctoPrintSettings submitted, string? apiKey, OctoPrintSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return (new OctoPrintSettings
        {
            Url = (admin ? submitted.Url : stored.Url)?.Trim() ?? string.Empty,
            DisableCertCheck = admin ? submitted.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? submitted.UseCustomCertificate : stored.UseCustomCertificate,
            Header = submitted.Header?.Trim() ?? string.Empty,
            HeaderToggle = submitted.HeaderToggle,
            RefreshMs = submitted.RefreshMs,
        }, admin ? apiKey?.Trim() : null);
    }

    internal static AdminError? Validate(OctoPrintSettings settings, string? apiKey)
    {
        if (settings.Url.Length > MaxUrlLength || (settings.Url.Length > 0 && !IntegrationServer.TryNormalize(settings.Url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The OctoPrint URL must be an http or https address.");
        }

        if (settings.Header.Length > MaxHeaderLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the title to {MaxHeaderLength} characters.");
        }

        if ((apiKey?.Length ?? 0) > MaxApiKeyLength)
        {
            return AdminError.Invalid("API key");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }

    /// <summary>Same normalized URL and a certificate check at least as strict: where the stored key may go.</summary>
    internal static bool MayKeepApiKey(OctoPrintSettings saved, OctoPrintSettings next) =>
        Upstream.SameAddress(saved.Url, next.Url) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));
}
