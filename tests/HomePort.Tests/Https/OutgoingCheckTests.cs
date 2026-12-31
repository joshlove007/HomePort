using System.Net;
using System.Net.Sockets;
using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Homepage.Widgets.Calendar;
using HomePort.Web.Https;
using HomePort.Web.Mail;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Https;

public sealed class OutgoingCheckTests
{
    private static readonly IPAddress Server = IPAddress.Parse("192.168.1.10");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Everything_switched_on_is_listed_by_host_and_port_only()
    {
        await using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp { Host = "films.example.com", BackendUrl = "http://192.168.1.10:7878/films" });
            db.GatedApps.Add(new GatedApp { Host = "files.example.com", BackendUrl = "https://nas.example.com" });
            db.GatedApps.Add(new GatedApp { Host = "old.example.com", BackendUrl = "http://off.example.com", Enabled = false });
            await db.SaveChangesAsync(Ct);
            var store = new SettingsStore(db, TimeProvider.System);
            await store.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Hosts = ["dc1.example.com:3269, dc2.example.com"], UseSsl = true }, Ct);
            await store.SaveAsync(MailSettings.Section, new MailSettings { Host = "smtp.example.com", Port = 465 }, Ct);
            await store.SaveAsync(ShipSettings.Section, new ShipSettings { Url = "ship.example.com:9000", LinkUrl = "http://link.example.com" }, Ct);
            await store.SaveAsync(SeerrSsoSettings.Section, new SeerrSsoSettings { Enabled = false, Url = "http://off.example.com" }, Ct);
            await store.SaveAsync(OidcProviderSettings.SectionFor("generic"), new OidcProviderSettings { Enabled = true, DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration" }, Ct);
            await store.SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true }, Ct);
            db.HomepageItems.AddRange(new HomepageItem { Type = "ship", Enabled = true }, new HomepageItem { Type = "calendar", Enabled = true });
            var alerts = new SecurityAlertSettings();
            alerts.Webhook.Enabled = true;
            await store.SaveAsync(SecurityAlertSettings.Section, alerts, Ct);
            db.Settings.Add(new SettingsSection { Name = "homepage.emby", Json = "not json" });
            await db.SaveChangesAsync(Ct);
        });
        await using var scope = factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await secrets.SetAsync(SecurityAlertSettings.WebhookUrlName, "https://name:hidden@hook.example.com/hidden?key=hidden", Ct);
        await secrets.SetAsync(CalendarSettings.IcalSecret, "https://calendar.example.com/hidden.ics", Ct);

        var found = await OutgoingCheck.ListAsync(scope.ServiceProvider, Ct);
        Assert.Equal(
            [
                ("192.168.1.10", 7878, "App films.example.com"), ("calendar.example.com", 443, "Calendar feed"), ("dc1.example.com", 3269, "Directory"), ("dc2.example.com", 3269, "Directory"),
                ("hook.example.com", 443, "Security alerts (webhook)"), ("id.example.com", 443, "Single sign-on"), ("nas.example.com", 443, "App files.example.com"),
                ("ship.example.com", 9000, "Homepage: SHIP"), ("smtp.example.com", 465, "Email"),
            ],
            found.OrderBy(address => address.Host, StringComparer.Ordinal).Select(address => (address.Host, address.Port, address.UsedBy)));
        Assert.DoesNotContain("hidden", string.Join(' ', found), StringComparison.Ordinal);

        // Switched off, their settings are still there, but nothing connects.
        await factory.UpdateAsync(async db =>
        {
            await db.HomepageItems.ExecuteUpdateAsync(item => item.SetProperty(i => i.Enabled, false), Ct);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(OidcSettings.Section, new OidcSettings(), Ct);
        });
        await using var later = factory.Services.CreateAsyncScope();
        Assert.Equal(
            ["App files.example.com", "App films.example.com", "Directory", "Email", "Security alerts (webhook)"],
            (await OutgoingCheck.ListAsync(later.ServiceProvider, Ct)).Select(address => address.UsedBy).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task It_really_connects_and_finds_what_is_on_the_server()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var taken = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        taken.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var closed = ((IPEndPoint)taken.LocalEndPoint!).Port;

        // This machine stands for the server, at 127.0.0.1.
        var networks = new HostNetworks(TimeProvider.System)
        {
            Read = () => new NetworkFacts([(IPAddress.Loopback, IPNetwork.Parse("127.0.0.0/8")), Lan, Bridge], [IPAddress.Parse("10.250.80.1")], Container: true),
        };
        var never = new TaskCompletionSource<IPAddress[]>();
        var check = new OutgoingCheck(networks)
        {
            Timeout = TimeSpan.FromSeconds(3),
            Resolve = (name, _) => name switch
            {
                "nas.example.com" => Task.FromResult<IPAddress[]>([IPAddress.Loopback]),
                "slow.example.com" => never.Task,
                _ => throw new SocketException((int)SocketError.HostNotFound),
            },
        };
        var report = await check.RunAsync(
            [
                new("nas.example.com", open, "One"), new("NAS.example.com", open, "Two"), new("127.0.0.1", closed, "Closed"),
                new("gone.example.com", 443, "Gone"), new("slow.example.com", 443, "Slow"),
            ], [IPAddress.Loopback], Lan.Item1, Ct);

        Assert.Equal(["Closed", "Gone", "One+Two", "Slow"], report.Results.Select(result => string.Join('+', result.UsedBy)));
        Assert.Equal(["Closed", "Gone", "Slow"], report.Unreachable.Select(result => result.UsedBy[0]));
        Assert.Equal(["Closed", "One"], report.OnServer.Select(result => result.UsedBy[0]));
        Assert.Contains("can't find", report.Results[1].Problem, StringComparison.Ordinal);
        Assert.Contains("too long", report.Results[3].Problem, StringComparison.Ordinal);
        // Nothing answers at Docker's gateway.
        Assert.Equal((null, 0, "10.250.80.1"), (report.Gateway, report.ExtraHosts.Count, Assert.Single(report.Tried).ToString()));
        Assert.Empty((await check.RunAsync([new("nas.example.com", open, "One")], [], null, Ct)).OnServer);
    }

    // A container with an address of its own: the LAN on one card, Docker's bridge on the other, and one default route, to the router.
    private static readonly (IPAddress, IPNetwork) Lan = (IPAddress.Parse("192.168.1.250"), IPNetwork.Parse("192.168.1.0/24"));
    private static readonly (IPAddress, IPNetwork) Bridge = (IPAddress.Parse("10.250.80.10"), IPNetwork.Parse("10.250.80.0/24"));
    private static readonly (IPAddress, IPNetwork)[] LanIpv6 =
        [(IPAddress.Parse("fe80::250"), IPNetwork.Parse("fe80::/64")), (IPAddress.Parse("fd12:3456::250"), IPNetwork.Parse("fd12:3456::/64")), (IPAddress.Parse("2001:db8::250"), IPNetwork.Parse("2001:db8::/64"))];

    private const string Router = "192.168.1.1", Docker = "10.250.80.1";

    [Theory]
    // Exactly that, with and without IPv6 from the router: Docker's gateway isn't in a route, so it's assumed.
    [InlineData("lan bridge", Router, "192.168.1.10", null, Docker + " assumed")]
    [InlineData("lan ipv6 bridge", Router + " fe80::1", "192.168.1.10", null, Docker + " assumed")]
    [InlineData("lan ipv6 bridge", Router + " fe80::1", "192.168.1.10 fd12:3456::10", null, Docker + " assumed")]
    [InlineData("lan bridge", Router, "10.1.1.10", "192.168.1.250", Docker + " assumed")]
    // The default route left with the bridge: a route names it.
    [InlineData("lan bridge", Docker, "192.168.1.10", null, Docker)]
    // Only the home network, with IPv6 too.
    [InlineData("lan", Router, "192.168.1.10", null, "")]
    [InlineData("lan ipv6", Router + " fe80::1", "192.168.1.10", null, "")]
    [InlineData("lan", Router, "10.1.1.10", "192.168.1.250", "")]
    // The server in none of the networks: which one is at home isn't known.
    [InlineData("bridge", Docker, "192.168.1.10", null, "")]
    [InlineData("lan bridge", Router, "192.168.2.10", null, "")]
    [InlineData("lan", Router, "192.168.2.10", null, "")]
    // Docker's own gateway typed as the server's address.
    [InlineData("lan bridge", Router, Docker, null, "")]
    [InlineData("lan bridge", Router, "192.168.1.10 " + Docker, null, "")]
    public void The_router_at_home_is_never_taken_for_dockers_gateway(string cards, string gateways, string server, string? bound, string found)
    {
        var candidates = OutgoingCheck.Candidates(Facts(cards, gateways), OutgoingCheck.Parse(server).Addresses, bound is null ? null : IPAddress.Parse(bound));
        Assert.Equal(found, string.Join(' ', candidates.Select(one => one.Address + (one.Assumed ? " assumed" : string.Empty))));
    }

    [Fact]
    public void Outside_a_container_there_is_no_docker_gateway()
    {
        Assert.Empty(OutgoingCheck.Candidates(Facts("bridge", Docker) with { Container = false }, [Server], null));
        Assert.Empty(OutgoingCheck.Candidates(null, [Server], null));
    }

    [Theory]
    // Something on the server answers there, so it's the server.
    [InlineData("lan bridge", Router, "192.168.1.10", Docker + ":7878", Docker, true)]
    [InlineData("lan ipv6 bridge", Router + " fe80::1", "192.168.1.10", Docker + ":7878 [fe80::1]:7878", Docker, true)]
    [InlineData("lan bridge", Docker, "192.168.1.10", Docker + ":7878", Docker, false)]
    // Nothing does, for one because the bridge's gateway has another address than the first.
    [InlineData("lan bridge", Router, "192.168.1.10", "10.250.80.254:7878", null, false)]
    // The server in none of the networks, and the router answers at the same port as an app.
    [InlineData("lan bridge", Router, "192.168.2.10", Router + ":7878 " + Docker + ":7878", null, false)]
    [InlineData("lan", Router, "192.168.2.10", Router + ":7878", null, false)]
    [InlineData("bridge", Docker, "192.168.1.10", Docker + ":7878", null, false)]
    [InlineData("lan bridge", Router, "192.168.1.10", Docker + ":443", null, false)]
    [InlineData("lan bridge", Router, "192.168.1.10 " + Docker, Router + ":7878", null, false)]
    [InlineData("lan bridge", Router, "", Docker + ":7878", null, false)]
    public async Task Dockers_gateway_is_only_suggested_when_something_on_the_server_answers_there(
        string cards, string gateways, string server, string answers, string? gateway, bool assumed)
    {
        var typed = OutgoingCheck.Parse(server).Addresses;
        var at = typed.Count > 0 ? typed[0] : Server;
        var check = Check(Facts(cards, gateways), at, $"{answers} {at}:7878 {at}:443");
        var report = await check.RunAsync([new("films.example.com", 7878, "Films"), new("nas.example.com", 443, "Files")], typed, null, Ct);
        Assert.Equal((gateway, assumed), (report.Gateway?.ToString(), report.Assumed));
        Assert.Equal(typed.Count > 0 && (cards == "bridge" || server == "192.168.2.10"), report.Elsewhere);
        Assert.Equal(gateway is null ? [] : [$"\"films.example.com:{gateway}\""], report.ExtraHosts);
        Assert.Equal(gateway is null, report.OnServer.All(result => result.ThroughDocker is null));
    }

    [Fact]
    public async Task Only_names_that_answer_there_at_all_their_ports_get_a_line()
    {
        var check = Check(Facts("lan bridge", Router), Server, $"{Server}:80 {Server}:443 {Server}:7878 {Docker}:7878 {Docker}:80");
        var report = await check.RunAsync(
            [new("films.example.com", 7878, "Films"), new("nas.example.com", 80, "Files"), new("nas.example.com", 443, "Photos"), new("mail.example.com", 443, "Mail"), new("192.168.1.10", 7878, "Address")],
            [Server], null, Ct);
        Assert.Equal(["\"films.example.com:10.250.80.1\""], report.ExtraHosts);
        Assert.Equal("nas.example.com 443", Assert.Single(report.Partly) is var (host, missing) ? $"{host} {string.Join(',', missing)}" : null);
    }

    private static NetworkFacts Facts(string cards, string gateways)
    {
        var parts = cards.Split(' ');
        List<(IPAddress Address, IPNetwork Network)> lan = [.. parts.Contains("lan") ? [Lan] : Array.Empty<(IPAddress, IPNetwork)>(), .. parts.Contains("ipv6") ? LanIpv6 : []];
        List<(IPAddress Address, IPNetwork Network)> bridge = parts.Contains("bridge") ? [Bridge] : [];
        List<(IPAddress Address, IPNetwork Network)> loopback = [(IPAddress.Loopback, IPNetwork.Parse("127.0.0.0/8")), (IPAddress.IPv6Loopback, IPNetwork.Parse("::1/128"))];
        return new NetworkFacts([.. loopback, .. lan, .. bridge], [.. gateways.Split(' ').Select(IPAddress.Parse)], Container: true,
            [.. new[] { loopback, lan, bridge }.Select(card => card.ConvertAll(own => own.Address))]);
    }

    // Every name leads to the server, and only the answers named answer.
    private static OutgoingCheck Check(NetworkFacts facts, IPAddress server, string answers)
    {
        var open = answers.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(IPEndPoint.Parse).ToHashSet();
        return new OutgoingCheck(new HostNetworks(TimeProvider.System) { Read = () => facts })
        {
            Resolve = (_, _) => Task.FromResult<IPAddress[]>([server]),
            Connect = (addresses, port, _) => addresses.Any(address => open.Contains(new IPEndPoint(address, port))) ? Task.CompletedTask
                : Task.FromException(new SocketException((int)SocketError.ConnectionRefused)),
        };
    }

    [Fact]
    public void The_servers_addresses_are_read_as_typed()
    {
        Assert.Equal(["192.168.1.10", "192.168.1.11", "fd00::1"], OutgoingCheck.Parse(" 192.168.1.10, 192.168.1.11\nfd00::1 ").Addresses.Select(address => address.ToString()));
        Assert.Equal((0, null), (OutgoingCheck.Parse(null).Addresses.Count, OutgoingCheck.Parse("  ").Problem));
        foreach (var bad in new[] { "nas.example.com", "192.168.1", "10", string.Join(' ', Enumerable.Range(1, 11).Select(i => $"192.168.1.{i}")) })
        {
            Assert.NotNull(OutgoingCheck.Parse(bad).Problem);
        }
    }
}
