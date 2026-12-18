using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Pihole;

namespace HomePort.Web.Homepage.Widgets.Pihole;

/// <summary>What one configured Pi-hole answered, with the name it's shown under (its host and port).</summary>
internal sealed record PiholeServerResult(string Name, PiholeResult Result);

/// <summary>Reads the saved Pi-hole settings and password and asks each Pi-hole. Shared by the card, the compat routes and the admin page.</summary>
internal static class PiholeSource
{
    /// <summary>The integration client's name (<c>AddIntegrationClient</c>).</summary>
    public const string ClientName = "pihole";

    /// <summary>The saved settings and password, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(PiholeSettings Settings, string? Token)> ReadSavedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<PiholeSettings>(PiholeSettings.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(PiholeSettings.TokenSecret, cancellationToken)
        ), cancellationToken);

    /// <summary>
    /// The request's snapshot of the saved settings and password (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what
    /// the gate checked is what the card and the compat route ask the Pi-holes with.
    /// </summary>
    public static Task<(PiholeSettings Settings, string? Token)> ReadSavedAsync(HomepageWidgetContext context) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, context.Aborted));

    /// <summary>Organizr's not_empty check for the item.</summary>
    public static string? MissingSetting(PiholeSettings settings) => PiholeSettings.Entries(settings.Url).Count == 0 ? "piholeURL" : null;

    /// <summary>Each Pi-hole's answer, in the configured order; null when the URL list isn't usable.</summary>
    public static async Task<IReadOnlyList<PiholeServerResult>?> LoadAsync(
        IServiceProvider services, PiholeSettings settings, string? token, bool fresh, CancellationToken cancellationToken)
    {
        if (settings.Servers() is not { } servers)
        {
            return null;
        }

        var passwords = PiholeSettings.Passwords(token, servers.Count);
        var clients = services.GetRequiredService<IntegrationClients>();
        var connections = services.GetRequiredService<PiholeConnections>();
        var results = await Task.WhenAll(servers.Select((server, i) =>
            connections.GetStatsAsync(Client, server, passwords[i], settings.ShowTopBlocked, fresh, cancellationToken)));
        return [.. servers.Select((server, i) => new PiholeServerResult(Name(server), results[i]))];

        PiholeClient Client(IntegrationServer server) => clients.Create<PiholeClient>(ClientName, server);
    }

    /// <summary>
    /// After the saved Pi-hole settings changed (and were committed): logs out and forgets the cached sessions of every
    /// Pi-hole that's no longer configured as saved. Best effort: a failure here never undoes or fails the save.
    /// </summary>
    public static async Task ReconcileAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (services.GetService<PiholeConnections>() is not { } connections)
        {
            return;
        }

        try
        {
            var (settings, token) = await ReadSavedAsync(services, cancellationToken);
            var servers = settings.Servers() ?? [];
            var passwords = PiholeSettings.Passwords(token, servers.Count);
            var clients = services.GetRequiredService<IntegrationClients>();
            await connections.RetainAsync(server => clients.Create<PiholeClient>(ClientName, server), servers.Select((server, i) => (server, passwords[i])));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The sessions expire on the Pi-holes anyway.
        }
    }

    /// <summary>How a Pi-hole is named on the card: host, and port when it isn't the scheme's default.</summary>
    public static string Name(IntegrationServer server) =>
        server.BaseUri.IsDefaultPort ? server.BaseUri.Host : $"{server.BaseUri.Host}:{server.BaseUri.Port}";

    /// <summary>What went wrong, for people (the card and the admin page).</summary>
    public static string Describe(PiholeOutcome outcome) => outcome switch
    {
        PiholeOutcome.Ok => "Connected.",
        PiholeOutcome.CredentialsRejected => "Pi-hole refused the password. With two-factor sign-in on, use an app password.",
        PiholeOutcome.Unreachable => "Pi-hole couldn't be reached.",
        _ => "Pi-hole answered with something HomePort couldn't read. Is this a Pi-hole v6?",
    };
}
