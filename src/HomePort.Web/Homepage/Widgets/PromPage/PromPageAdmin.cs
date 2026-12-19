using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.PromPage;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.PromPage;

/// <summary>
/// What the PromPage settings page does, testable without a browser. The URL, the token and the certificate options are
/// an admin's (as in the config API); co-admins change how the card looks. The stored token only goes to the address it
/// was saved for, with at least as strict a certificate check: changing either needs the token typed again.
/// </summary>
internal static class PromPageAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxHeaderLength = 100;

    public const int MaxTokenLength = 2000;

    public const string ReenterToken = "Enter the token again when you change the URL or weaken the certificate check.";

    /// <summary>Saves the settings and the token (<c>***Secure***</c> or null keeps it, empty removes it), and audits it.</summary>
    public static async Task<AdminError?> SaveAsync(
        HomePortDb db, SettingsStore settings, SecretStore secrets, TimeProvider time, CurrentUser caller, PromPageSettings submitted, string? token,
        CancellationToken cancellationToken)
    {
        var stored = await settings.GetAsync<PromPageSettings>(PromPageSettings.Section, cancellationToken);
        var (next, key) = Effective(submitted, token, stored, caller);
        if (Validate(next, key) is { } invalid)
        {
            return invalid;
        }

        if (SecretStore.KeepsStored(key) && !MayKeepToken(stored, next) && await secrets.ExistsAsync(PromPageSettings.TokenSecret, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterToken);
        }

        await settings.SaveAsync(PromPageSettings.Section, next, cancellationToken);
        await secrets.ApplyAsync(PromPageSettings.TokenSecret, key, cancellationToken);
        AdminAudit.Add(db, caller, time, "homepage.update", SecretStore.KeepsStored(key) ? "PromPage settings" : "PromPage settings and token");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Tries the form (saved or not) with one uncached call. The token is the one typed, or the stored one while the
    /// connection is still the saved one. Never throws; the message names the kind of failure only.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser caller, PromPageSettings form, string? token, CancellationToken cancellationToken)
    {
        try
        {
            var (stored, storedToken) = await PromPageFeed.ReadSavedAsync(services, cancellationToken);
            var (next, key) = Effective(form, token, stored, caller);
            if (Validate(next, key) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (next.Server() is not { } server)
            {
                return (false, "Enter PromPage's URL first.");
            }

            if (SecretStore.KeepsStored(key))
            {
                if (!MayKeepToken(stored, next) && storedToken is not null)
                {
                    return (false, ReenterToken);
                }

                key = storedToken;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await PromPageFeed.FetchAsync(services.GetRequiredService<IntegrationClients>(), server, key, timeout.Token);
            return reading.Outcome switch
            {
                UpstreamOutcome.Ok => (true, $"Connected. PromPage reports {reading.Services.Count} service(s)."),
                UpstreamOutcome.Refused => (false, "PromPage (or the proxy in front of it) didn't accept the token."),
                _ => (false, "PromPage answered, but not with its services. Check the URL."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, "PromPage couldn't be reached. Check the URL and the certificate options.");
        }
    }

    /// <summary><paramref name="submitted"/>, with the stored URL, certificate options and token unless the caller is an admin.</summary>
    internal static (PromPageSettings Settings, string? Token) Effective(PromPageSettings submitted, string? token, PromPageSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        return (new PromPageSettings
        {
            Url = (admin ? submitted.Url : stored.Url)?.Trim() ?? string.Empty,
            DisableCertCheck = admin ? submitted.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? submitted.UseCustomCertificate : stored.UseCustomCertificate,
            Header = submitted.Header?.Trim() ?? string.Empty,
            HeaderToggle = submitted.HeaderToggle,
            Compact = submitted.Compact,
            ShowUptime = submitted.ShowUptime,
            RefreshMs = submitted.RefreshMs,
        }, admin ? token?.Trim() : null);
    }

    internal static AdminError? Validate(PromPageSettings settings, string? token)
    {
        if (settings.Url.Length > MaxUrlLength || (settings.Url.Length > 0 && !IntegrationServer.TryNormalize(settings.Url, out _)))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "The PromPage URL must be an http or https address.");
        }

        if (settings.Header.Length > MaxHeaderLength)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, $"Keep the title to {MaxHeaderLength} characters.");
        }

        if ((token?.Length ?? 0) > MaxTokenLength)
        {
            return AdminError.Invalid("Token");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }

    /// <summary>Same normalized URL and a certificate check at least as strict: where the stored token may go.</summary>
    internal static bool MayKeepToken(PromPageSettings saved, PromPageSettings next) =>
        Upstream.SameAddress(saved.Url, next.Url) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));
}
