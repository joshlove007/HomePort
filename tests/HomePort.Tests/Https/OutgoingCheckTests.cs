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
            await store.SaveAsync(LdapSettings.Section, new LdapSettings { Enabled = true, Hosts = ["dc1.example.com, dc2.example.com:3269"], UseSsl = true }, Ct);
            await store.SaveAsync(MailSettings.Section, new MailSettings { Host = "smtp.example.com", Port = 465 }, Ct);
            await store.SaveAsync(ShipSettings.Section, new ShipSettings { Url = "ship.example.com:9000", LinkUrl = "http://link.example.com" }, Ct);
            await store.SaveAsync(SeerrSsoSettings.Section, new SeerrSsoSettings { Enabled = false, Url = "http://off.example.com" }, Ct);
            await store.SaveAsync(OidcProviderSettings.SectionFor("custom"), new OidcProviderSettings { Enabled = true, DiscoveryUrl = "https://id.example.com/.well-known/openid-configuration" }, Ct);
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
            found.OrderBy(address => address.Host, StringComparer.Ordinal).Select(address => (address.Host, address.Port, address.UsedBy.Split(": ") is ["Single sign-on", _] ? "Single sign-on" : address.UsedBy)));
        Assert.DoesNotContain("hidden", string.Join(' ', found), StringComparison.Ordinal);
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

        // This machine stands for the server, at 127.0.0.1, and for Docker's gateway, at 127.0.0.2.
        var networks = new HostNetworks(TimeProvider.System)
        {
            Read = () => new NetworkFacts([(IPAddress.Loopback, IPNetwork.Parse("127.0.0.0/8")), (IPAddress.Parse("10.250.80.10"), IPNetwork.Parse("10.250.80.0/24"))], [IPAddress.Parse("10.250.80.1")], Container: true),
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
            ], [IPAddress.Loopback], Ct);

        Assert.Equal(["Closed", "Gone", "One+Two", "Slow"], report.Results.Select(result => string.Join('+', result.UsedBy)));
        Assert.Equal(["Closed", "Gone", "Slow"], report.Unreachable.Select(result => result.UsedBy[0]));
        Assert.Equal(["Closed", "One"], report.OnServer.Select(result => result.UsedBy[0]));
        Assert.Contains("can't find", report.Results[1].Problem, StringComparison.Ordinal);
        Assert.Contains("too long", report.Results[3].Problem, StringComparison.Ordinal);
        Assert.Equal(["\"nas.example.com:10.250.80.1\""], report.ExtraHosts);
        Assert.Empty((await check.RunAsync([new("nas.example.com", open, "One")], [], Ct)).OnServer);
    }

    [Fact]
    public void Dockers_gateway_is_the_one_of_the_network_the_server_isnt_in()
    {
        var bridge = (IPAddress.Parse("10.250.80.10"), IPNetwork.Parse("10.250.80.0/24"));
        var lan = (IPAddress.Parse("192.168.1.250"), IPNetwork.Parse("192.168.1.0/24"));
        var router = IPAddress.Parse("192.168.1.1");
        Assert.Equal("10.250.80.1", OutgoingCheck.DockerGateway(new([bridge], [IPAddress.Parse("10.250.80.1")], true), [Server])?.ToString());
        Assert.Equal("10.250.80.1", OutgoingCheck.DockerGateway(new([lan, bridge], [router], true), [Server])?.ToString());
        Assert.Null(OutgoingCheck.DockerGateway(new([lan, bridge], [router], true), []));
        Assert.Null(OutgoingCheck.DockerGateway(new([lan], [router], true), [Server]));
        Assert.Null(OutgoingCheck.DockerGateway(new([bridge], [], false), [Server]));
        Assert.Null(OutgoingCheck.DockerGateway(null, [Server]));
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
