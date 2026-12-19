using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Monitorr;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.Monitorr;

/// <summary>
/// What the Monitorr settings page does, testable without a browser. The URL and the certificate options are an
/// admin's (as in the config API): they decide where HomePort's server connects. Co-admins change how the card looks.
/// </summary>
internal static class MonitorrAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxHeaderLength = 100;

    /// <summary>Saves the settings and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, TimeProvider time, CurrentUser caller, MonitorrSettings submitted, CancellationToken cancellationToken)
    {
        var stored = await settings.GetAsync<MonitorrSettings>(MonitorrSettings.Section, cancellationToken);
        var next = Effective(submitted, stored, caller);
        if (Validate(next) is { } invalid)
        {
            return invalid;
        }

        await settings.SaveAsync(MonitorrSettings.Section, next, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", "Monitorr settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Tries the form (saved or not) with one uncached call. Never throws; the message names the kind of failure only.</summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser caller, MonitorrSettings form, CancellationToken cancellationToken)
    {
        try
        {
            var stored = await MonitorrFeed.ReadSavedAsync(services, cancellationToken);
            var next = Effective(form, stored, caller);
            if (Validate(next) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (next.Server() is not { } server)
            {
                return (false, "Enter Monitorr's URL first.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await MonitorrFeed.FetchAsync(services.GetRequiredService<IntegrationClients>(), server, timeout.Token);
            return reading.Outcome == UpstreamOutcome.Ok
                ? (true, $"Connected. Monitorr reports {reading.Services.Count} service(s).")
                : (false, "Monitorr answered, but not with its service list. Check the URL.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, "Monitorr couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary><paramref name="submitted"/>, with the stored URL and certificate options unless the caller is an admin.</summary>
    internal static MonitorrSettings Effective(MonitorrSettings submitted, MonitorrSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return new MonitorrSettings
        {
            Url = (admin ? submitted.Url : stored.Url)?.Trim() ?? string.Empty,
            DisableCertCheck = admin ? submitted.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? submitted.UseCustomCertificate : stored.UseCustomCertificate,
            Header = submitted.Header?.Trim() ?? string.Empty,
            HeaderToggle = submitted.HeaderToggle,
            Compact = submitted.Compact,
            RefreshMs = submitted.RefreshMs,
        };
    }

    internal static AdminError? Validate(MonitorrSettings settings)
    {
        if (settings.Url.Length > MaxUrlLength || (settings.Url.Length > 0 && !IntegrationServer.TryNormalize(settings.Url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The Monitorr URL must be an http or https address.");
        }

        if (settings.Header.Length > MaxHeaderLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the title to {MaxHeaderLength} characters.");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }
}
