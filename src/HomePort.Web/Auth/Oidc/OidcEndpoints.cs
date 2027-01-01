using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Compat;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// OIDC routes. The Organizr-compatible ones (<c>/api/v2/oidc/...</c>, where existing redirect URIs point) are mapped
/// by <see cref="OidcCompatEndpoints"/> and handled here; HomePort's own routes are mapped by <see cref="MapOidcEndpoints"/>.
/// </summary>
internal static partial class OidcEndpoints
{
    public const string CertificatePath = "/admin/oidc/entra/homeport-entra.cer";

    public static IEndpointRouteBuilder MapOidcEndpoints(this IEndpointRouteBuilder app)
    {
        // The public part only: what an admin uploads to the app registration.
        app.MapGet(CertificatePath, (EntraCertificate certificates) =>
            certificates.Current is { } certificate
                ? Results.File(EntraCertificate.PublicCertificate(certificate), "application/pkix-cert", "homeport-entra.cer")
                : Results.NotFound())
            .RequireGroup(GroupLevels.CoAdmin);

        // A signed-in user links an identity to their account; the only way admins get SSO (spec §9 item 7).
        app.MapGet("/oidc/{provider}/link", async (HttpContext http, string provider, string? ticket) =>
        {
            provider = provider.ToLowerInvariant();
            var config = await OidcConfig.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
            if (!config.IsUsable(provider))
            {
                return Results.NotFound();
            }

            // The page that sent them here made a ticket once they confirmed it's them (OidcLinkTickets). A provider that
            // can't be reached gives it back, so trying again doesn't need another confirmation.
            var caller = CurrentUser.From(http);
            var cache = http.RequestServices.GetRequiredService<IMemoryCache>();
            if (!OidcLinkTickets.Take(cache, ticket, caller.SessionId, provider))
            {
                return OidcErrors.Page(http, "Linking a sign-in starts on HomePort's own page, and each start works once. Go to Account > Security and use Link my account there.", retry: AccountLinkEndpoints.Section);
            }

            try
            {
                return Results.Redirect(await AccountLinkEndpoints.ToProviderAsync(http, OidcPresets.Find(provider)!, config.GetProvider(provider), ticket!, chooseAccount: true));
            }
            catch (Exception exception) when (IsProviderFailure(exception))
            {
                OidcLinkTickets.GiveBack(cache, ticket, caller.SessionId);
                // "Try again" asks for this same link (with its ticket), not a sign-in.
                LogStartFailed(Logger(http), exception, provider);
                return OidcErrors.Page(http, exception is OidcConfigurationException ? exception.Message : "The identity provider can't be reached right now. Try again in a moment.",
                    retry: http.Request.Path + http.Request.QueryString);
            }
        }).RequireGroup(GroupLevels.AnySignedIn);

        app.MapGet(OidcConfirm.Path, (HttpContext http, string provider, string? rd, string? signins) =>
                OidcConfirm.StartAsync(http, provider.ToLowerInvariant(), rd, signIns: signins is not null))
            .RequireGroup(GroupLevels.AnySignedIn);
        app.MapGet(OidcConfirm.DonePath, (HttpContext http, string? confirm, string? page, string? provider) => OidcConfirm.DonePage(http, confirm, page, provider));

        app.MapAccountLinkEndpoints();
        app.MapConfirmEndpoints();
        app.MapGet(OidcShipStep.Path, (Delegate)OidcShipStep.StartAsync);

        app.MapOidcLogoutEndpoints();
        return app;
    }

    /// <summary><c>GET /api/v2/oidc/providers</c>: enabled providers keyed by id, or an empty array.</summary>
    public static async Task<IResult> ProvidersAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        var providers = config.UsableProviders().ToDictionary(p => p.Preset.Id, p => (object)new { name = p.Preset.NameFor(p.Settings), enabled = true });
        return OrganizrResponse.Success(providers.Count == 0 ? Array.Empty<object>() : providers);
    }

    /// <summary><c>GET /api/v2/oidc/{provider}/authorize</c>: 302 to the identity provider, or Organizr's JSON errors.</summary>
    public static async Task<IResult> AuthorizeAsync(HttpContext http, string provider, string? rd)
    {
        provider = provider.ToLowerInvariant();
        var config = await OidcConfig.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        if (!config.Global.Enabled)
        {
            return OrganizrResponse.Error("OIDC is not enabled", StatusCodes.Status403Forbidden);
        }

        if (!config.IsUsable(provider))
        {
            return OrganizrResponse.Error($"Provider not enabled: {provider}", StatusCodes.Status404NotFound);
        }

        try
        {
            var (preset, settings) = (OidcPresets.Find(provider)!, config.GetProvider(provider));
            return Results.Redirect(await OidcFlow.StartAsync(http, preset, settings, rd, linkUserId: null, await OidcChooser.OptionsAsync(http, preset, settings)));
        }
        catch (Exception exception) when (IsProviderFailure(exception))
        {
            LogStartFailed(Logger(http), exception, provider);
            // Somebody who clicked "Sign in with ..." gets a page; Organizr's own clients get its JSON.
            if (http.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                return OidcErrors.Page(await OidcRefusals.ForStartAsync(http, provider, exception, rd));
            }

            return OrganizrResponse.Error("Failed to generate authorization URL", StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary><c>GET /api/v2/oidc/{provider}/callback</c>: the redirect URI registered at the identity provider.</summary>
    public static Task<IResult> CallbackAsync(HttpContext http, string provider) =>
        OidcFlow.CompleteAsync(http, provider.ToLowerInvariant());

    /// <summary><c>GET /api/v2/oidc/{provider}/test</c> (level 1): checks the saved settings' discovery document.</summary>
    public static async Task<IResult> TestAsync(HttpContext http, string provider)
    {
        var preset = OidcPresets.Find(provider.ToLowerInvariant());
        if (preset is null)
        {
            return OrganizrResponse.Error("Provider not found", StatusCodes.Status404NotFound);
        }

        var saved = await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(preset.Id), http.RequestAborted);
        var (status, message) = await TestDiscoveryAsync(http.RequestServices.GetRequiredService<OidcHttp>(), preset, saved, http.RequestAborted);
        return status == StatusCodes.Status200OK ? OrganizrResponse.Success(message: message) : OrganizrResponse.Error(message, status);
    }

    /// <summary>The connection test from docs/spec/api/settings.md ("OIDC test"), also behind the admin page's button.</summary>
    public static async Task<(int Status, string Message)> TestDiscoveryAsync(OidcHttp oidc, OidcPreset preset, OidcProviderSettings provider, CancellationToken cancellationToken)
    {
        if (preset.DiscoveryUrlFor(provider) is not { } url)
        {
            return (StatusCodes.Status422UnprocessableEntity, "Discovery URL not configured");
        }

        if (string.IsNullOrWhiteSpace(provider.ClientId))
        {
            return (StatusCodes.Status422UnprocessableEntity, "Client ID not configured");
        }

        if (!OidcHttp.IsSecureUrl(url))
        {
            return (StatusCodes.Status422UnprocessableEntity, $"Discovery URL must be an https address {OidcHttp.HttpsOnly}");
        }

        OidcDiscovery discovery;
        try
        {
            discovery = await oidc.GetDiscoveryAsync(url, fresh: true, cancellationToken);
        }
        catch (OidcConfigurationException exception)
        {
            return (StatusCodes.Status500InternalServerError, exception.Message);
        }
        catch (Exception exception) when (IsProviderFailure(exception) && !cancellationToken.IsCancellationRequested)
        {
            return (StatusCodes.Status500InternalServerError, "Failed to fetch discovery document");
        }

        return discovery.MissingField() is { } missing
            ? (StatusCodes.Status500InternalServerError, $"Discovery document missing: {missing}")
            : (StatusCodes.Status200OK, $"OIDC connection successful - Issuer: {discovery.Issuer}");
    }

    private static bool IsProviderFailure(Exception exception) =>
        exception is HttpRequestException or JsonException or InvalidOperationException or UriFormatException or TaskCanceledException or NotSupportedException;

    private static ILogger Logger(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(OidcEndpoints));

    [LoggerMessage(EventId = 411, Level = LogLevel.Warning, Message = "OIDC: couldn't start a sign-in with {Provider}")]
    private static partial void LogStartFailed(ILogger logger, Exception exception, string provider);
}
