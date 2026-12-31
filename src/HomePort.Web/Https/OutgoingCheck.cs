using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Calendar;
using HomePort.Web.Mail;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.ShuckStop;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Settings;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Https;

/// <summary>Something HomePort's server connects to: a host and port only, as the rest of an address can hold a key.</summary>
/// <param name="UsedBy">What needs it, as the admin pages call it.</param>
internal sealed record OutgoingAddress(string Host, int Port, string UsedBy);

/// <param name="Addresses">What <paramref name="Host"/> leads to from here.</param>
/// <param name="Problem">Why it can't be reached now, or null when it answers.</param>
/// <param name="OnServer">It's at one of the server's addresses the Admin gave.</param>
/// <param name="ThroughDocker">For one on the server: whether it also answers at Docker's gateway. Null when there's none to try.</param>
public sealed record OutgoingResult(
    string Host, int Port, IReadOnlyList<string> UsedBy, IReadOnlyList<IPAddress> Addresses, string? Problem, bool OnServer, bool? ThroughDocker)
{
    public bool IsName => !IPAddress.TryParse(Host, out _);
}

/// <param name="Gateway">Docker's gateway: the server itself, as a container on its Docker network reaches it. Null when HomePort can't tell.</param>
internal sealed record OutgoingReport(IReadOnlyList<OutgoingResult> Results, IPAddress? Gateway)
{
    public IReadOnlyList<OutgoingResult> OnServer => [.. Results.Where(result => result.OnServer)];

    public IReadOnlyList<OutgoingResult> Unreachable => [.. Results.Where(result => result.Problem is not null)];

    /// <summary>The Compose lines that send names of the server to Docker's gateway.</summary>
    public IReadOnlyList<string> ExtraHosts => Gateway is null ? [] :
        [.. OnServer.Where(result => result.IsName).Select(result => $"\"{result.Host}:{Gateway}\"").Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// Tries everything HomePort's server connects to: the gate's apps, the homepage, the directory, single sign-on, mail and
/// alerts. For a container that gets an address of its own (docs/https.md): it and its server often can't reach each other on
/// the home network then, and everything at the server's own address stops. It only opens a connection and closes it again,
/// without sending anything, and changes nothing.
/// </summary>
internal sealed class OutgoingCheck(HostNetworks networks)
{
    public const int MaxServerAddresses = 10;

    private const int AtOnce = 16;

    /// <summary>For one address, finding its name included.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Finds a name's addresses; tests set it.</summary>
    public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; } = Dns.GetHostAddressesAsync;

    /// <summary>The server's addresses as typed, separated by commas or spaces, or what's wrong with them.</summary>
    public static (IReadOnlyList<IPAddress> Addresses, string? Problem) Parse(string? text)
    {
        var addresses = new List<IPAddress>();
        foreach (var part in (text ?? string.Empty).Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IPAddress.TryParse(part, out var address) || (address.AddressFamily == AddressFamily.InterNetwork && part.Count(c => c == '.') != 3))
            {
                return ([], $"\"{(part.Length > 60 ? part[..60] + "…" : part)}\" isn't an IP address like 192.168.1.10.");
            }

            addresses.Add(HostNetworks.Plain(address));
        }

        return addresses.Count > MaxServerAddresses ? ([], $"At most {MaxServerAddresses} addresses.") : (addresses, null);
    }

    /// <param name="outgoing">From <see cref="ListAsync"/>.</param>
    /// <param name="server">The server's own addresses, from <see cref="Parse"/>.</param>
    public async Task<OutgoingReport> RunAsync(IReadOnlyList<OutgoingAddress> outgoing, IReadOnlyList<IPAddress> server, CancellationToken cancellationToken)
    {
        var wanted = outgoing
            .GroupBy(address => (Host: address.Host.ToLowerInvariant(), address.Port))
            .Select(group => (group.Key.Host, group.Key.Port, UsedBy: group.Select(address => address.UsedBy).Distinct(StringComparer.Ordinal).ToList())).ToList();
        networks.Refresh();
        var gateway = DockerGateway(networks.Facts, server);
        var results = new ConcurrentBag<OutgoingResult>();
        await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = cancellationToken }, async (one, token) =>
        {
            var (addresses, problem) = await TryAsync(one.Host, one.Port, token);
            var onServer = addresses.Any(server.Contains);
            results.Add(new OutgoingResult(one.Host, one.Port, one.UsedBy, addresses, problem, onServer,
                onServer && gateway is not null ? (await TryAsync(gateway.ToString(), one.Port, token)).Problem is null : null));
        });
        return new OutgoingReport([.. results.OrderBy(result => result.UsedBy[0], StringComparer.CurrentCultureIgnoreCase).ThenBy(result => result.Host, StringComparer.Ordinal).ThenBy(result => result.Port)], gateway);
    }

    /// <summary>
    /// The gateway of the container's Docker network, which is the server. Of a network the server has one of its addresses in,
    /// the home network, the gateway is the router instead.
    /// </summary>
    internal static IPAddress? DockerGateway(NetworkFacts? facts, IReadOnlyList<IPAddress> server) =>
        facts is not { Container: true } ? null
        : facts.Own.Where(own => !IPAddress.IsLoopback(own.Address) && !server.Any(own.Network.Contains))
            .Select(own => facts.Gateways.FirstOrDefault(own.Network.Contains) ?? HostNetworks.First(own.Network))
            .OfType<IPAddress>().Distinct().ToList() is [var only] ? only : null;

    /// <summary>What's saved and switched on. A section that can't be read is left out: its own page says so.</summary>
    internal static async Task<IReadOnlyList<OutgoingAddress>> ListAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var found = new List<OutgoingAddress>();
        foreach (var app in await db.GatedApps.AsNoTracking().Where(app => app.Enabled).Select(app => new { app.Host, app.PathPrefix, app.BackendUrl }).ToListAsync(cancellationToken))
        {
            AddUrl(app.BackendUrl, $"App {app.Host}{app.PathPrefix}");
        }

        var widgets = services.GetRequiredService<HomepageWidgets>().All;
        foreach (var row in await db.Settings.AsNoTracking().ToListAsync(cancellationToken))
        {
            if (Labels(row.Name) is not { } label || Read(row.Json) is not { } json || (json["enabled"] is JsonValue on && on.TryGetValue<bool>(out var enabled) && !enabled))
            {
                continue;
            }

            switch (row.Name)
            {
                case LdapSettings.Section when As<LdapSettings>(json) is { } ldap:
                    var (hosts, port, _) = ldap.Endpoints();
                    found.AddRange(hosts.Select(host => new OutgoingAddress(host, port, label)));
                    break;
                case MailSettings.Section when As<MailSettings>(json) is { } mail:
                    if (mail.Host.Trim() is { Length: > 0 } smtp)
                    {
                        found.Add(new OutgoingAddress(smtp, mail.Port, label));
                    }

                    break;
                case ShuckStopSettings.Section:
                    AddUrl(json["feedUrl"] is JsonValue feed && feed.TryGetValue<string>(out var url) ? url : null, label);
                    break;
                default:
                    foreach (var address in CredentialBindings.ServerAddressesForImport(row.Name, json))
                    {
                        AddUrl(address.Address, label);
                    }

                    break;
            }
        }

        // Addresses that are secrets. Only their host and port go any further.
        var secrets = services.GetRequiredService<SecretStore>();
        foreach (var feed in CredentialBindings.SecretAddressesForImport(CalendarSettings.IcalSecret, await secrets.GetAsync(CalendarSettings.IcalSecret, cancellationToken) ?? string.Empty))
        {
            AddUrl(feed, "Calendar feed");
        }

        var alerts = await SecurityAlertConfig.ReadAsync(services, cancellationToken);
        if (alerts.Settings.Webhook.Enabled)
        {
            AddUrl(alerts.WebhookUrl, "Security alerts (webhook)");
        }

        if (alerts.Settings.Ntfy.Enabled)
        {
            AddUrl(alerts.Settings.Ntfy.Server, "Security alerts (ntfy)");
        }

        return [.. found.Where(address => address.Host.Length > 0 && address.Port is > 0 and <= IPEndPoint.MaxPort)];

        // Null for a section that isn't about connecting anywhere.
        string? Labels(string section) =>
            section switch
            {
                LdapSettings.Section => "Directory",
                MailSettings.Section => "Email",
                JellyfinSsoSettings.Section => "Jellyfin sign-on",
                SeerrSsoSettings.Section => "Seerr sign-on",
                HealthChecksPluginSettings.Section => "HealthChecks plugin",
                ShuckStopSettings.Section => "ShuckStop plugin",
                _ => null,
            }
            ?? (OidcPresets.All.FirstOrDefault(preset => OidcProviderSettings.SectionFor(preset.Id) == section) is { } provider
                ? provider.DefaultName == "Single sign-on" ? provider.DefaultName : $"Single sign-on: {provider.DefaultName}" : null)
            ?? (section.StartsWith("homepage.", StringComparison.Ordinal)
                ? $"Homepage: {widgets.FirstOrDefault(widget => widget.SettingsSection == section)?.Title ?? section["homepage.".Length..]}" : null);

        void AddUrl(string? text, string usedBy)
        {
            text = text?.Trim() ?? string.Empty;
            if (Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : "http://" + text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.Port > 0)
            {
                found.Add(new OutgoingAddress(uri.IdnHost, uri.Port, usedBy));
            }
        }
    }

    private static T? As<T>(JsonObject json) where T : class
    {
        try
        {
            return json.Deserialize<T>(JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject? Read(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<(IReadOnlyList<IPAddress> Addresses, string? Problem)> TryAsync(string host, int port, CancellationToken cancellationToken)
    {
        IReadOnlyList<IPAddress> addresses = [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
                ? [HostNetworks.Plain(literal)]
                : [.. (await Resolve(host, limit.Token).WaitAsync(limit.Token)).Select(HostNetworks.Plain).Distinct()];
            if (addresses.Count == 0)
            {
                return (addresses, NoName);
            }

            using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync([.. addresses], port, limit.Token);
            return (addresses, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (addresses, addresses.Count == 0 ? "Finding its name took too long." : $"No answer within {Timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} seconds.");
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException or NotSupportedException)
        {
            return (addresses, addresses.Count == 0 ? NoName
                : (exception as SocketException)?.SocketErrorCode == SocketError.ConnectionRefused ? "It refuses the connection: nothing is running at that port."
                : "There's no way to it from here.");
        }
    }

    private const string NoName = "HomePort can't find this name.";
}
