using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.HomeAssistant;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;

namespace HomePort.Web.Homepage.Widgets.AppCards;

/// <summary>
/// What an app card's settings page does, testable without a browser. Where HomePort connects (the URL, the
/// certificate options), the secret, what it reads (Home Assistant's entities) and where the card's link goes are an
/// admin's; co-admins change how the card looks. A stored secret only goes to the address it was saved for, with at
/// least as strict a certificate check: changing either needs it typed again.
/// </summary>
internal static class AppCardAdmin
{
    public const int MaxUrlLength = 2000;

    public const int MaxHeaderLength = 100;

    public const int MaxSecretLength = 4000;

    public const int MaxEntitiesLength = 2000;

    public const int MaxLimit = 20;

    public const string AdminsOnly = "Only admins can change the connection or test it.";

    public static string ReenterSecret(AppCardApp app) =>
        $"Enter the {app.SecretLabel?.ToLowerInvariant()} again when you change the URL or weaken the certificate check.";

    /// <summary>
    /// Saves the settings and the secret for the caller as they are now (<c>***Secure***</c> or null keeps the secret,
    /// empty removes it), and audits it.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, AppCardApp app, CurrentUser caller, AppCardSettings form, string? secret, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var stored = await store.GetAsync<AppCardSettings>(app.Section, cancellationToken);
        var (next, key) = Effective(app, form, secret, stored, caller);
        if (Validate(app, next, key) is { } invalid)
        {
            return invalid;
        }

        if (app.SecretName is { } name && SecretStore.KeepsStored(key) && !MayKeepSecret(stored, next) && await secrets.ExistsAsync(name, cancellationToken))
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, ReenterSecret(app));
        }

        await store.SaveAsync(app.Section, next, cancellationToken);
        if (app.SecretName is { } secretName)
        {
            await secrets.ApplyAsync(secretName, key, cancellationToken);
        }

        var changedSecret = app.SecretName is not null && !SecretStore.KeepsStored(key);
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "homepage.update",
            changedSecret ? $"{app.Title} settings and {app.SecretLabel?.ToLowerInvariant()}" : $"{app.Title} settings");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Admins only: tries the form (saved or not) with one uncached call. The secret is the one typed, or the stored one
    /// while the connection is still the saved one. Never throws; the message names the kind of failure only.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(
        IServiceProvider services, AppCardApp app, CurrentUser opener, AppCardSettings form, string? secret, CancellationToken cancellationToken)
    {
        try
        {
            var db = services.GetRequiredService<HomePortDb>();
            var caller = await AdminPage.ResolveCallerAsync(db, opener, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);
            if (caller is not { GroupId: GroupLevels.Admin })
            {
                return (false, caller is null ? AdminError.NotAuthorized.Message : AdminsOnly);
            }

            var (stored, storedSecret) = await AppCardFeed.ReadSavedAsync(app, services, cancellationToken);
            var (next, key) = Effective(app, form, secret, stored, caller);
            if (Validate(app, next, key) is { } invalid)
            {
                return (false, invalid.Message);
            }

            if (app.Server(next) is not { } server)
            {
                return (false, $"Enter the {app.Title} {app.UrlLabel} first.");
            }

            if (app.SecretName is not null && SecretStore.KeepsStored(key))
            {
                if (!MayKeepSecret(stored, next) && storedSecret is not null)
                {
                    return (false, ReenterSecret(app));
                }

                key = storedSecret;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(IntegrationHttp.DefaultTimeout + TimeSpan.FromSeconds(5));
            var reading = await app.Fetch(new AppCardFetch(services.GetRequiredService<IntegrationClients>(), server, next, key, timeout.Token));
            return reading.Outcome switch
            {
                UpstreamOutcome.Ok => (true, $"Connected. {app.Title} answered."),
                UpstreamOutcome.Refused => (false, $"{app.Title} didn't accept the {app.SecretLabel?.ToLowerInvariant() ?? "request"}."),
                _ => (false, $"Something answered, but not as {app.Title} does. Check the {app.UrlLabel}."),
            };
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The exception's text can name the URL; it's never shown.
            return (false, $"{app.Title} couldn't be reached. Check the {app.UrlLabel} and the certificate options.");
        }
    }

    /// <summary>The form, with the stored connection, secret, entities and link unless the caller is an admin.</summary>
    internal static (AppCardSettings Settings, string? Secret) Effective(AppCardApp app, AppCardSettings form, string? secret, AppCardSettings stored, CurrentUser caller)
    {
        var admin = caller.GroupId == GroupLevels.Admin;
        var source = admin ? form : stored;
        return (new AppCardSettings
        {
            Url = source.Url?.Trim() ?? string.Empty,
            DisableCertCheck = source.DisableCertCheck,
            UseCustomCertificate = source.UseCustomCertificate,
            LinkUrl = source.LinkUrl?.Trim() ?? string.Empty,
            Entities = app.EntitiesHelp is null ? string.Empty : string.Join(", ", source.EntityIds()),
            Header = form.Header?.Trim() ?? string.Empty,
            HeaderToggle = form.HeaderToggle,
            ShowLink = form.ShowLink,
            Limit = form.Limit,
            RefreshMs = form.RefreshMs,
        }, admin ? secret?.Trim() : null);
    }

    internal static AdminError? Validate(AppCardApp app, AppCardSettings settings, string? secret)
    {
        if (settings.Url.Length > MaxUrlLength || (settings.Url.Length > 0 && app.Server(settings) is null))
        {
            return Invalid($"The {app.Title} {app.UrlLabel} must be an http or https address.");
        }

        if (settings.LinkUrl.Length > MaxUrlLength || (settings.LinkUrl.Length > 0 && !IntegrationServer.TryNormalize(settings.LinkUrl, out _)))
        {
            return Invalid("The link must be an http or https address.");
        }

        if (settings.Header.Length > MaxHeaderLength)
        {
            return Invalid($"Keep the title to {MaxHeaderLength} characters.");
        }

        var entities = settings.EntityIds();
        if (settings.Entities.Length > MaxEntitiesLength || entities.Count > HomeAssistantClient.MaxEntities || entities.Any(id => !HomeAssistantClient.IsEntityId(id)))
        {
            return Invalid($"List up to {HomeAssistantClient.MaxEntities} entity ids, like sensor.living_room_temperature.");
        }

        if (app.HasLimit && settings.Limit is < 1 or > MaxLimit)
        {
            return Invalid($"Show 1 to {MaxLimit} entries.");
        }

        if ((secret?.Length ?? 0) > MaxSecretLength)
        {
            return AdminError.Invalid(app.SecretLabel ?? "Secret");
        }

        return Upstream.CheckRefresh(settings.RefreshMs);
    }

    /// <summary>Same normalized URL and a certificate check at least as strict: where the stored secret may go.</summary>
    internal static bool MayKeepSecret(AppCardSettings saved, AppCardSettings next) =>
        Upstream.SameAddress(saved.Url, next.Url) &&
        !CertificateCheck.Weakens((saved.DisableCertCheck, saved.UseCustomCertificate), (next.DisableCertCheck, next.UseCustomCertificate));

    private static AdminError Invalid(string message) => new(StatusCodes.Status422UnprocessableEntity, message);
}
