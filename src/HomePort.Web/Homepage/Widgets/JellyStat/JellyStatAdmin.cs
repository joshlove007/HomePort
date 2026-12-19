using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.JellyStat;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Homepage.Widgets.JellyStat;

/// <summary>What the JellyStat settings page edits: the settings and the API key field (<c>***Secure***</c> keeps it).</summary>
internal sealed class JellyStatForm
{
    public JellyStatSettings Settings { get; set; } = new();

    public string? ApiKey { get; set; }
}

/// <summary>
/// The JellyStat settings page's rules, testable without a browser. The addresses, the API key and the certificate
/// options are an admin's; co-admins change how the card looks. The stored key only goes to the addresses it was saved
/// for (the internal URL, and the public one it falls back to) with at least as strict a certificate check: changing
/// either needs the key typed again.
/// </summary>
internal static class JellyStatAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxApiKeyLength = 500;

    public const string ReenterApiKey = "Enter the API key again when you change an address or weaken the certificate check.";

    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, JellyStatForm form, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var stored = await store.GetAsync<JellyStatSettings>(JellyStatSettings.Section, cancellationToken);
        var (next, key) = Effective(form, stored, caller);
        if (Validate(next, key) is { } invalid)
        {
            return invalid;
        }

        if (SecretStore.KeepsStored(key) && !MayKeepApiKey(stored, next) && await secrets.ExistsAsync(JellyStatSettings.ApiKeySecret, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterApiKey);
        }

        await store.SaveAsync(JellyStatSettings.Section, next, cancellationToken);
        await secrets.ApplyAsync(JellyStatSettings.ApiKeySecret, key, cancellationToken);
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update",
            SecretStore.KeepsStored(key) ? "JellyStat settings" : "JellyStat settings and API key");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Admin only, since it calls whatever address is typed: one uncached call with the form (saved or not) and the key
    /// typed or, while the connection is the saved one, the stored key. A message for people, never an exception's text.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(IServiceProvider services, CurrentUser caller, JellyStatForm form, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin)
        {
            return (false, "Only admins can test the connection.");
        }

        var (stored, storedKey) = await JellyStatFeed.ReadSavedAsync(services, cancellationToken);
        var (next, key) = Effective(form, stored, caller);
        if (Validate(next, key) is { } invalid)
        {
            return (false, invalid.Message);
        }

        if (next.Server() is not { } server)
        {
            return (false, "Enter JellyStat's URL first.");
        }

        if (SecretStore.KeepsStored(key))
        {
            if (storedKey is not null && !MayKeepApiKey(stored, next))
            {
                return (false, ReenterApiKey);
            }

            key = storedKey;
        }

        if (string.IsNullOrEmpty(key))
        {
            return (false, "Enter the API key (JellyStat: Settings, API Keys).");
        }

        return await ProbeAsync(services, server, key, cancellationToken) switch
        {
            UpstreamOutcome.Ok => (true, "Connected to JellyStat."),
            UpstreamOutcome.Refused => (false, "JellyStat didn't accept the API key."),
            UpstreamOutcome.BadAnswer => (false, "JellyStat answered, but not as its API does. Check the URL."),
            _ => (false, "JellyStat couldn't be reached. Check the URL and the certificate options."),
        };
    }

    /// <summary>One uncached call to the library overview. Never throws.</summary>
    public static async Task<UpstreamOutcome> ProbeAsync(IServiceProvider services, IntegrationServer server, string apiKey, CancellationToken cancellationToken)
    {
        try
        {
            var answer = await services.GetRequiredService<IntegrationClients>().Create<JellyStatClient>(JellyStatFeed.ClientName, server)
                .GetLibraryOverviewAsync(apiKey, cancellationToken);
            return answer.IsRejected ? UpstreamOutcome.Refused
                : answer.Body is { ValueKind: System.Text.Json.JsonValueKind.Array } ? UpstreamOutcome.Ok
                : UpstreamOutcome.BadAnswer;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return Upstream.OutcomeOf(exception);
        }
    }

    /// <summary>The form, with the stored addresses, certificate options and key unless the caller is an admin, and the stored refresh interval.</summary>
    internal static (JellyStatSettings Settings, string? ApiKey) Effective(JellyStatForm form, JellyStatSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        var s = form.Settings;
        return (new JellyStatSettings
        {
            Url = (admin ? s.Url : stored.Url)?.Trim() ?? string.Empty,
            InternalUrl = (admin ? s.InternalUrl : stored.InternalUrl)?.Trim() ?? string.Empty,
            DisableCertCheck = admin ? s.DisableCertCheck : stored.DisableCertCheck,
            UseCustomCertificate = admin ? s.UseCustomCertificate : stored.UseCustomCertificate,
            DisplayMode = string.Equals(s.DisplayMode, JellyStatSettings.Iframe, StringComparison.OrdinalIgnoreCase) ? JellyStatSettings.Iframe : JellyStatSettings.Native,
            Days = s.Days,
            ShowLibraries = s.ShowLibraries,
            ShowUsers = s.ShowUsers,
            ShowMostWatched = s.ShowMostWatched,
            ShowRecentActivity = s.ShowRecentActivity,
            MaxItems = s.MaxItems,
            ShowMostWatchedMovies = s.ShowMostWatchedMovies,
            ShowMostWatchedShows = s.ShowMostWatchedShows,
            ShowMostListenedMusic = s.ShowMostListenedMusic,
            MostWatchedCount = s.MostWatchedCount,
            IframeHeight = s.IframeHeight,
            IframeScrolling = s.IframeScrolling,
            RefreshMs = stored.RefreshMs,
        }, admin ? form.ApiKey?.Trim() : null);
    }

    internal static AdminError? Validate(JellyStatSettings settings, string? apiKey)
    {
        foreach (var url in new[] { settings.Url, settings.InternalUrl })
        {
            if (url.Length > MaxUrlLength || (url.Length > 0 && !IntegrationServer.TryNormalize(url, out _)))
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, "JellyStat's addresses must be http or https URLs.");
            }
        }

        if (!SecretStore.KeepsStored(apiKey) && apiKey.Length > 0 && (apiKey.Length > MaxApiKeyLength || !JellyStatClient.IsUsableKey(apiKey)))
        {
            return AdminError.Invalid("API key");
        }

        return settings.Days is < 1 or > JellyStatSettings.MaxDays ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"Count 1 to {JellyStatSettings.MaxDays} days.")
            : settings.MaxItems is < 1 or > JellyStatSettings.MaxListItems || settings.MostWatchedCount is < 1 or > JellyStatSettings.MaxListItems
                ? new AdminError(StatusCodes.Status422UnprocessableEntity, $"Lists show 1 to {JellyStatSettings.MaxListItems} rows.")
            : settings.IframeHeight is < 200 or > 4000 ? new AdminError(StatusCodes.Status422UnprocessableEntity, "Make the frame 200 to 4000 pixels high.")
            : null;
    }

    /// <summary>The same addresses (normalized) and a certificate check at least as strict: where the stored key may go.</summary>
    internal static bool MayKeepApiKey(JellyStatSettings saved, JellyStatSettings next) =>
        Upstream.SameAddress(saved.Url, next.Url) && Upstream.SameAddress(saved.InternalUrl, next.InternalUrl) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));
}
