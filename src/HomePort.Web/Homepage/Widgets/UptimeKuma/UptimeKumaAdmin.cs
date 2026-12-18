using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.UptimeKuma;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.UptimeKuma;

/// <summary>
/// What the Uptime Kuma settings page does, testable without a browser. The URL, the API key and the certificate
/// options are an admin's (as in the config API); co-admins change how the card looks. The stored key only goes to the
/// address it was saved for, with at least as strict a certificate check: changing either needs the key typed again.
/// </summary>
internal static class UptimeKumaAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxHeaderLength = 100;

    public const int MaxApiKeyLength = 500;

    public const string ReenterApiKey = "Enter the API key again when you change the URL or weaken the certificate check.";

    /// <summary>Saves the settings and the API key (<c>***Secure***</c> or null keeps it, empty removes it), and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, SecretStore secrets, TimeProvider time, CurrentUser caller, UptimeKumaSettings submitted, string? apiKey,
        CancellationToken cancellationToken)
    {
        var stored = await settings.GetAsync<UptimeKumaSettings>(UptimeKumaSettings.Section, cancellationToken);
        var (next, key) = Effective(submitted, apiKey, stored, caller);
        if (Validate(next, key) is { } invalid)
        {
            return invalid;
        }

        if (KeepsApiKey(key) && !MayKeepApiKey(stored, next) && await secrets.ExistsAsync(UptimeKumaSettings.ApiKeySecret, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterApiKey);
        }

        await settings.SaveAsync(UptimeKumaSettings.Section, next, cancellationToken);
        await secrets.ApplyAsync(UptimeKumaSettings.ApiKeySecret, key, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", KeepsApiKey(key) ? "Uptime Kuma settings" : "Uptime Kuma settings and API key");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Tries the form (saved or not) with one uncached call. The key is the one typed, or the stored one while the
    /// connection is still the saved one. Never throws; the message names the kind of failure only.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser caller, UptimeKumaSettings form, string? apiKey, CancellationToken cancellationToken)
    {
        try
        {
            var (stored, storedKey) = await UptimeKumaFeed.ReadSavedAsync(services, cancellationToken);
            var (next, key) = Effective(form, apiKey, stored, caller);
            if (Validate(next, key) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (next.Server() is not { } server)
            {
                return (false, "Enter Uptime Kuma's URL first.");
            }

            if (KeepsApiKey(key))
            {
                if (!MayKeepApiKey(stored, next) && storedKey is not null)
                {
                    return (false, ReenterApiKey);
                }

                key = storedKey;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await UptimeKumaFeed.FetchAsync(services.GetRequiredService<IntegrationClients>(), server, key, timeout.Token);
            return reading.Outcome switch
            {
                UpstreamOutcome.Ok => (true, $"Connected. Uptime Kuma reports {reading.Monitors.Count} monitor(s)."),
                UpstreamOutcome.Refused => (false, "Uptime Kuma didn't accept the API key."),
                _ => (false, "Uptime Kuma answered, but not with its metrics. Check the URL."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, "Uptime Kuma couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary><paramref name="submitted"/>, with the stored URL, certificate options and key unless the caller is an admin.</summary>
    internal static (UptimeKumaSettings Settings, string? ApiKey) Effective(UptimeKumaSettings submitted, string? apiKey, UptimeKumaSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return (new UptimeKumaSettings
        {
            Url = (admin ? submitted.Url : stored.Url)?.Trim() ?? string.Empty,
            DisableCertCheck = admin ? submitted.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? submitted.UseCustomCertificate : stored.UseCustomCertificate,
            Header = submitted.Header?.Trim() ?? string.Empty,
            HeaderToggle = submitted.HeaderToggle,
            Compact = submitted.Compact,
            ShowLatency = submitted.ShowLatency,
            RefreshMs = submitted.RefreshMs,
        }, admin ? apiKey : null);
    }

    internal static AdminError? Validate(UptimeKumaSettings settings, string? apiKey)
    {
        if (settings.Url.Length > MaxUrlLength || (settings.Url.Length > 0 && !IntegrationServer.TryNormalize(settings.Url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The Uptime Kuma URL must be an http or https address.");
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

    internal static bool KeepsApiKey(string? apiKey) => apiKey is null || apiKey == SecretStore.Masked;

    /// <summary>Same normalized URL and a certificate check at least as strict: where the stored key may go.</summary>
    internal static bool MayKeepApiKey(UptimeKumaSettings saved, UptimeKumaSettings next) =>
        Upstream.SameAddress(saved.Url, next.Url) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));
}
