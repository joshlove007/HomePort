using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.AdGuard;

namespace HomePort.Web.Homepage.Widgets.AdGuard;

/// <summary>Reads the saved AdGuard Home settings and password and asks AdGuard Home. Shared by the card, the compat routes and the admin page.</summary>
internal static class AdGuardSource
{
    /// <summary>The integration client's name (<c>AddIntegrationClient</c>).</summary>
    public const string ClientName = "adguard";

    /// <summary>The saved settings and password, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(AdGuardSettings Settings, string? Password)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<AdGuardSettings>(AdGuardSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(AdGuardSettings.PasswordSecret, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of the saved settings and password (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what
    /// the gate checked is what the card and the compat route ask AdGuard Home with.
    /// </summary>
    public static Task<(AdGuardSettings Settings, string? Password)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>Organizr's not_empty check for the item.</summary>
    public static string? MissingSetting(AdGuardSettings settings) => string.IsNullOrWhiteSpace(settings.Url) ? "adguardURL" : null;

    /// <summary>AdGuard Home's answer; null when the URL isn't a usable http(s) URL.</summary>
    public static async Task<AdGuardResult?> LoadAsync(
        IServiceProvider services, AdGuardSettings settings, string? password, bool fresh, CancellationToken cancellationToken)
    {
        if (settings.Server() is not { } server)
        {
            return null;
        }

        var client = services.GetRequiredService<IntegrationClients>().Create<AdGuardClient>(ClientName, server);
        return await services.GetRequiredService<AdGuardConnections>().GetStatsAsync(client, server, Credentials(settings, password), fresh, cancellationToken);
    }

    /// <summary>The sign-in to send: none when no user name is set (an AdGuard Home without users).</summary>
    public static AdGuardCredentials? Credentials(AdGuardSettings settings, string? password) =>
        string.IsNullOrEmpty(settings.Username) ? null : new AdGuardCredentials(settings.Username, password ?? string.Empty);

    /// <summary>What went wrong, for people (the card and the admin page).</summary>
    public static string Describe(AdGuardOutcome outcome) => outcome switch
    {
        AdGuardOutcome.Ok => "Connected.",
        AdGuardOutcome.CredentialsRejected => "AdGuard Home refused the user name and password.",
        AdGuardOutcome.Unreachable => "AdGuard Home couldn't be reached.",
        _ => "AdGuard Home answered with something HomePort couldn't read. Check the URL.",
    };
}
