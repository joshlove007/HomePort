using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.UniFi;

namespace HomePort.Web.Homepage.Widgets.Unifi;

/// <summary>Reads the saved UniFi settings and password and calls the controller with them. Shared by the card, the compat routes and the admin page.</summary>
internal static class UnifiConnect
{
    /// <summary>The integration client's name (<c>AddIntegrationClient</c>).</summary>
    public const string ClientName = "unifi";

    /// <summary>
    /// The saved settings and password (null when none is stored or it can't be decrypted), read as one snapshot
    /// (<see cref="SettingsSnapshot"/>) that has ended when this returns.
    /// </summary>
    public static Task<(UnifiSettings Settings, string? Password)> LoadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<UnifiSettings>(UnifiSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(UnifiSettings.PasswordSecret, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of the saved settings and password (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what
    /// the gate checked is what the card and the compat route call the controller with.
    /// </summary>
    public static Task<(UnifiSettings Settings, string? Password)> LoadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => LoadSavedAsync(context.Services, context.Aborted));

    /// <summary>Organizr's not_empty check for the item: the first missing key's Organizr name, or null.</summary>
    public static string? MissingSetting(UnifiSettings settings, string? password) =>
        string.IsNullOrWhiteSpace(settings.Url) ? "unifiURL"
        : string.IsNullOrEmpty(settings.Username) ? "unifiUsername"
        : string.IsNullOrEmpty(password) ? "unifiPassword"
        : null;

    public static Task<UnifiResult> HealthAsync(IServiceProvider services, UnifiSettings settings, string password, bool fresh, CancellationToken cancellationToken) =>
        settings.Server() is { } server
            ? services.GetRequiredService<UnifiConnections>().GetHealthAsync(Client(services, server), server, new(settings.Username, password), settings.Site, fresh, cancellationToken)
            : Task.FromResult(new UnifiResult(UnifiOutcome.BadUrl));

    public static Task<UnifiResult> SitesAsync(IServiceProvider services, UnifiSettings settings, string password, CancellationToken cancellationToken) =>
        settings.Server() is { } server
            ? services.GetRequiredService<UnifiConnections>().GetSitesAsync(Client(services, server), server, new(settings.Username, password), cancellationToken)
            : Task.FromResult(new UnifiResult(UnifiOutcome.BadUrl));

    /// <summary>What went wrong, for people (the admin page and the card).</summary>
    public static string Describe(UnifiOutcome outcome) => outcome switch
    {
        UnifiOutcome.Ok => "Connected.",
        UnifiOutcome.BadUrl => "The controller URL isn't a valid http(s) URL.",
        UnifiOutcome.CredentialsRejected => "The controller refused the user name or password.",
        UnifiOutcome.NotOnUnifiOs => "UniFi OS consoles always use the site \"default\".",
        UnifiOutcome.Unreachable => "The controller couldn't be reached.",
        _ => "The controller answered with an error. Check the site name.",
    };

    private static UnifiClient Client(IServiceProvider services, IntegrationServer server) =>
        services.GetRequiredService<IntegrationClients>().Create<UnifiClient>(ClientName, server);
}
