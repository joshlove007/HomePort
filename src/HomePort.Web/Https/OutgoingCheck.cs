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

/// <param name="Gateway">
/// Docker's gateway: the server itself, as a container on its Docker network reaches it. Only once something on the server
/// really answered there; null when HomePort can't tell.
/// </param>
/// <param name="Assumed">No route names <paramref name="Gateway"/>: it's the network's first address, where Docker usually puts it.</param>
/// <param name="Tried">What could have been Docker's gateway.</param>
/// <param name="Elsewhere">None of the container's networks has one of the server's addresses, so nothing was tried.</param>
internal sealed record OutgoingReport(IReadOnlyList<OutgoingResult> Results, IPAddress? Gateway, bool Assumed, IReadOnlyList<IPAddress> Tried, bool Elsewhere = false)
{
    public IReadOnlyList<OutgoingResult> OnServer => [.. Results.Where(result => result.OnServer)];

    public IReadOnlyList<OutgoingResult> Unreachable => [.. Results.Where(result => result.Problem is not null)];

    /// <summary>The Compose lines that send names of the server to Docker's gateway: only names that answer there at every port HomePort uses.</summary>
    public IReadOnlyList<string> ExtraHosts => Gateway is null ? [] :
        [.. NamesOnServer.Where(name => name.All(result => result.ThroughDocker == true)).Select(name => $"\"{name.Key}:{Gateway}\"")];

    /// <summary>Names that answer at Docker's gateway at some of their ports only, with the ports where they don't.</summary>
    public IReadOnlyList<(string Host, IReadOnlyList<int> Missing)> Partly => Gateway is null ? [] :
        [.. NamesOnServer.Where(name => name.Any(result => result.ThroughDocker == true) && name.Any(result => result.ThroughDocker != true))
            .Select(name => (name.Key, (IReadOnlyList<int>)[.. name.Where(result => result.ThroughDocker != true).Select(result => result.Port)]))];

    private IEnumerable<IGrouping<string, OutgoingResult>> NamesOnServer => OnServer.Where(result => result.IsName).GroupBy(result => result.Host, StringComparer.Ordinal);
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

    // Routers answer at these themselves, so an answer there doesn't show that it's the server.
    private static readonly int[] RouterPorts = [22, 53, 80, 443, 8080, 8443];

    /// <summary>For one address, finding its name included.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>Finds a name's addresses; tests set it.</summary>
    public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; } = Dns.GetHostAddressesAsync;

    /// <summary>Opens a connection to one of the addresses and closes it, or throws; tests set it.</summary>
    public Func<IReadOnlyList<IPAddress>, int, CancellationToken, Task> Connect { get; set; } = async (addresses, port, cancellationToken) =>
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync([.. addresses], port, cancellationToken);
    };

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
    /// <param name="bound">HomePort's own address on the home network, if one was chosen for https.</param>
    public async Task<OutgoingReport> RunAsync(IReadOnlyList<OutgoingAddress> outgoing, IReadOnlyList<IPAddress> server, IPAddress? bound, CancellationToken cancellationToken)
    {
        var wanted = outgoing
            .GroupBy(address => (Host: address.Host.ToLowerInvariant(), address.Port))
            .Select(group => (group.Key.Host, group.Key.Port, UsedBy: group.Select(address => address.UsedBy).Distinct(StringComparer.Ordinal).ToList())).ToList();
        networks.Refresh();
        var facts = networks.Facts;
        var candidates = Candidates(facts, server, bound);
        var results = new ConcurrentBag<OutgoingResult>();
        var answers = new ConcurrentBag<(IPAddress Gateway, int Port)>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(wanted, options, async (one, token) =>
        {
            var (addresses, problem) = await TryAsync(one.Host, one.Port, token);
            results.Add(new OutgoingResult(one.Host, one.Port, one.UsedBy, addresses, problem, addresses.Any(server.Contains), null));
        });

        var ports = results.Where(result => result.OnServer).Select(result => result.Port).Distinct();
        await Parallel.ForEachAsync(candidates.SelectMany(candidate => ports.Select(port => (candidate.Address, Port: port))), options, async (one, token) =>
        {
            if ((await TryAsync(one.Address.ToString(), one.Port, token)).Problem is null)
            {
                answers.Add(one);
            }
        });

        var gateway = candidates.FirstOrDefault(candidate => answers.Any(answer => answer.Gateway.Equals(candidate.Address) && !RouterPorts.Contains(answer.Port)));
        return new OutgoingReport(
            [.. results.Select(result => result.OnServer && gateway.Address is { } docker ? result with { ThroughDocker = answers.Contains((docker, result.Port)) } : result)
                .OrderBy(result => result.UsedBy[0], StringComparer.CurrentCultureIgnoreCase).ThenBy(result => result.Host, StringComparer.Ordinal).ThenBy(result => result.Port)],
            gateway.Address, gateway.Assumed, [.. candidates.Select(candidate => candidate.Address)],
            Elsewhere: facts is { Container: true } && server.Count > 0 && Home(facts, server, bound).Count == 0);
    }

    /// <summary>
    /// What can be the gateway of the container's Docker network, which is the server. Never the gateway of the home network,
    /// where the server or HomePort's own address is: that's the router. When none of the networks is known to be that one, any
    /// gateway can be the router, so there are none. The others are only tried (<see cref="RunAsync"/>), not believed.
    /// IPv4 only, like Docker's own networks unless someone changed that; a router's IPv6 addresses would only confuse this.
    /// </summary>
    internal static IReadOnlyList<(IPAddress Address, bool Assumed)> Candidates(NetworkFacts? facts, IReadOnlyList<IPAddress> server, IPAddress? bound)
    {
        if (facts is not { Container: true })
        {
            return [];
        }

        var networks = Networks(facts);
        IPAddress? RouteOf(IPNetwork network) => facts.Gateways.FirstOrDefault(gateway => gateway.AddressFamily == AddressFamily.InterNetwork && network.Contains(gateway));

        // Docker's gateway typed as the server's address: which of the other networks is the home one can't be told then.
        if (networks.Exists(own => server.Any(address => address.Equals(RouteOf(own.Network)) || address.Equals(HostNetworks.First(own.Network)))))
        {
            return [];
        }

        var home = Home(facts, server, bound);
        return home.Count == 0 ? [] : [.. networks.Where(own => !home.Contains(own.Address))
            .Select(own => (Route: RouteOf(own.Network), First: HostNetworks.First(own.Network)))
            .Where(one => (one.Route ?? one.First) is not null)
            .Select(one => (one.Route ?? one.First!, one.Route is null)).Distinct()];
    }

    private static List<(IPAddress Address, IPNetwork Network)> Networks(NetworkFacts facts) =>
        [.. facts.Own.Where(own => own.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(own.Address))];

    // HomePort's addresses on the home network. A card's other addresses are on the same network as the one that's known to be there.
    private static HashSet<IPAddress> Home(NetworkFacts facts, IReadOnlyList<IPAddress> server, IPAddress? bound) =>
        [.. Networks(facts).Where(own => server.Any(own.Network.Contains) || (bound is not null && own.Network.Contains(bound)))
            .SelectMany(own => facts.CardOf(own.Address))];

    /// <summary>What's saved and switched on. A section that can't be read is left out: its own page says so.</summary>
    internal static async Task<IReadOnlyList<OutgoingAddress>> ListAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var found = new List<OutgoingAddress>();
        foreach (var app in await db.GatedApps.AsNoTracking().Where(app => app.Enabled).Select(app => new { app.Host, app.PathPrefix, app.BackendUrl }).ToListAsync(cancellationToken))
        {
            AddUrl(app.BackendUrl, $"App {app.Host}{app.PathPrefix}");
        }

        // A widget is on by its place on the homepage, if that's used. Its settings stay when it's switched off.
        var widgets = services.GetRequiredService<HomepageWidgets>().All;
        var shown = (await db.HomepageItems.AsNoTracking().Where(item => item.Enabled).Select(item => item.Type).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        if (await HomepageTab.IsOffAsync(db, services.GetRequiredService<SettingsStore>(), cancellationToken))
        {
            shown.Clear();
        }

        var sections = widgets.Where(widget => shown.Contains(widget.Type)).Select(widget => widget.SettingsSection).ToHashSet(StringComparer.Ordinal);
        var signOn = (await services.GetRequiredService<SettingsStore>().GetAsync<OidcSettings>(OidcSettings.Section, cancellationToken)).Enabled;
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
        var feeds = sections.Contains(CalendarSettings.Section) ? await secrets.GetAsync(CalendarSettings.IcalSecret, cancellationToken) : null;
        foreach (var feed in CredentialBindings.SecretAddressesForImport(CalendarSettings.IcalSecret, feeds ?? string.Empty))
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

        // Null for a section that isn't about connecting anywhere, or that nothing uses now.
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
            ?? (signOn && OidcPresets.All.FirstOrDefault(preset => OidcProviderSettings.SectionFor(preset.Id) == section) is { } provider
                ? provider.DefaultName == "Single sign-on" ? provider.DefaultName : $"Single sign-on: {provider.DefaultName}" : null)
            ?? (sections.Contains(section)
                ? $"Homepage: {widgets.FirstOrDefault(widget => widget.SettingsSection == section)?.Title}" : null);

        void AddUrl(string? text, string usedBy)
        {
            text = text?.Trim() ?? string.Empty;
            if (Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : "http://" + text, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.Port > 0)
            {
                found.Add(new OutgoingAddress(uri.HostName(), uri.Port, usedBy));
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

            await Connect(addresses, port, limit.Token);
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
