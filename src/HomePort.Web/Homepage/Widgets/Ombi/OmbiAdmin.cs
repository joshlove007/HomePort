using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Ombi;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage.Widgets.Requests;

namespace HomePort.Web.Homepage.Widgets.Ombi;

/// <summary>
/// What the Ombi settings page does, testable without a browser. Where HomePort sends the API key (URL, certificate
/// options) and the key itself are Admin-only, and the stored key is only kept while the URL stays the same and the
/// certificate check isn't weakened, so nobody can point HomePort somewhere else and collect it. Co-Admins change the
/// list options. Every action re-reads the caller first (active session, still at least a Co-Admin).
/// </summary>
internal static class OmbiAdmin
{
    public const string ReenterKey = "Enter the API key again when you change the URL or weaken the certificate check.";

    /// <summary>Saves <paramref name="form"/>; <paramref name="apiKey"/> as <see cref="SecretStore.ApplyAsync"/> takes it (masked or null keeps it).</summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser opener, OmbiSettings form, string? apiKey, CancellationToken cancellationToken)
    {
        // Trimmed once, so the mask check and what's stored see the same value (" ***Secure*** " is the mask too).
        apiKey = apiKey?.Trim();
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

            if (await RequestAdmin.ValidateAsync(db, form.RequestGroupId, form.TvDefault, form.Limit, form.RefreshMs, cancellationToken) is { } invalid)
            {
                return invalid;
            }

            var isAdmin = caller.GroupId == GroupLevels.Admin;
            var stored = await store.GetAsync<OmbiSettings>(OmbiSettings.Section, cancellationToken);
            var next = Merge(stored, form, isAdmin);
            if (isAdmin)
            {
                if (next.Url.Length > 2000 || (next.Url.Length > 0 && next.Server() is null))
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, "The Ombi URL must be an http or https address.");
                }

                if (KeepsKey(apiKey) && next.Url.Length > 0 && !MayKeepKey(stored, next) && await secrets.ExistsAsync(OmbiSettings.ApiKeySecret, cancellationToken))
                {
                    return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterKey);
                }
            }

            await store.SaveAsync(OmbiSettings.Section, next, cancellationToken);
            var keyChanged = isAdmin && !KeepsKey(apiKey);
            if (keyChanged)
            {
                await secrets.ApplyAsync(OmbiSettings.ApiKeySecret, apiKey, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "homepage.update", keyChanged ? "Ombi settings and API key" : "Ombi settings");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>
    /// Lists the movie requests. Admins test the form as typed, with the typed key or (for the saved connection only)
    /// the stored one; Co-Admins test the saved settings. The message is fixed text, never an exception's.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, CurrentUser opener, OmbiSettings form, string? typedKey, CancellationToken cancellationToken)
    {
        typedKey = typedKey?.Trim();
        var db = services.GetRequiredService<HomePortDb>();
        if (await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken) is not { } caller)
        {
            return (false, AdminError.NotAuthorized.Message);
        }

        // The saved connection and key from one snapshot, so a save in between can't pair a new key with the old address.
        var (saved, stored) = await OmbiSource.ReadSavedAsync(services, cancellationToken);
        var settings = caller.GroupId == GroupLevels.Admin ? Merge(saved, form, isAdmin: true) : saved;
        var apiKey = caller.GroupId == GroupLevels.Admin && !KeepsKey(typedKey) ? typedKey : stored;
        if (KeepsKey(typedKey) && !MayKeepKey(saved, settings) && stored is not null)
        {
            return (false, ReenterKey);
        }

        if (settings.Server() is null || string.IsNullOrEmpty(apiKey))
        {
            return (false, "Enter Ombi's URL and API key first.");
        }

        return await TryAsync(OmbiSource.Connect(services, settings, apiKey), cancellationToken);
    }

    /// <summary>One list call: whether Ombi can be reached and takes the API key.</summary>
    internal static async Task<(bool Ok, string Message)> TryAsync(OmbiConnection connection, CancellationToken cancellationToken)
    {
        using var deadline = RequestAdmin.Deadline(cancellationToken);
        try
        {
            var requests = await connection.Client.GetRequestsAsync(connection.ApiKey, "movie", deadline.Token);
            return (true, $"Connected. Ombi has {requests.Count} movie request(s).");
        }
        catch (IntegrationException exception) when (exception.Status is 401 or 403)
        {
            return (false, "Ombi refused the API key.");
        }
        catch (IntegrationException exception) when (exception.Status is { } status)
        {
            return (false, $"Ombi answered {status}. Check the URL.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (false, "Ombi couldn't be reached or sent an answer HomePort couldn't read. Check the URL and the certificate options.");
        }
    }

    internal static bool KeepsKey(string? key) => key is null || key == SecretStore.Masked;

    /// <summary>Same normalized URL and a certificate check at least as strict: where the stored key may go.</summary>
    internal static bool MayKeepKey(OmbiSettings saved, OmbiSettings next) =>
        string.Equals(Address(saved), Address(next), StringComparison.Ordinal) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    /// <summary>The stored settings with what the caller may change taken from the form: Co-Admins only the list options.</summary>
    private static OmbiSettings Merge(OmbiSettings stored, OmbiSettings form, bool isAdmin) => new()
    {
        Url = isAdmin ? form.Url.Trim() : stored.Url,
        DisableCertCheck = isAdmin ? form.DisableCertCheck : stored.DisableCertCheck,
        UseCustomCertificate = isAdmin ? form.UseCustomCertificate : stored.UseCustomCertificate,
        Alias = form.Alias,
        RequestGroupId = form.RequestGroupId,
        LimitUser = form.LimitUser,
        RefreshMs = form.RefreshMs,
        TvDefault = form.TvDefault.Trim().ToLowerInvariant(),
        Limit = form.Limit,
        DefaultFilterAvailable = form.DefaultFilterAvailable,
        DefaultFilterUnavailable = form.DefaultFilterUnavailable,
        DefaultFilterApproved = form.DefaultFilterApproved,
        DefaultFilterUnapproved = form.DefaultFilterUnapproved,
        DefaultFilterDenied = form.DefaultFilterDenied,
    };

    private static string Address(OmbiSettings settings) =>
        IntegrationServer.TryNormalize(settings.Url, out var uri) ? uri.ToString() : (settings.Url ?? string.Empty).Trim();
}
