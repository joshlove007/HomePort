using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>The access log judges a request by the trusted networks it was let in by, also when they change meanwhile.</summary>
public sealed class GateLogNetworksTests
{
    [Fact]
    public async Task The_access_log_uses_the_requests_own_networks()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://portal.example.com"), ("HomePort:TrustedProxyNetworks:0", "10.9.0.1/32"), ("HomePort:GateAccessLog", "true")],
            TestServices = services => services.AddSingleton<IStartupFilter>(new ChangesNetworks()),
        };
        using var client = factory.AnonymousClient();
        using var log = new StringWriter();
        factory.Services.GetRequiredService<GateAccessLog>().Output = log;
        await factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true, LanNetworks = ["192.168.0.0/24"] });
            db.GatedApps.Add(new GatedApp { Host = "app.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, MinGroupId = GroupLevels.User });
            await db.SaveChangesAsync();
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(TestContext.Current.CancellationToken);

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        request.Headers.Host = "app.example.com";
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, "10.9.0.1");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-For", "192.168.0.50");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        for (var i = 0; i < 100 && log.ToString().Length == 0; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.Equal("192.168.0.50/32", factory.Services.GetRequiredService<HomePortOptions>().GetTrustedProxyNetworks().Single().ToString());
        var line = JsonElement.Parse(log.ToString().Split('\n')[0]);
        Assert.Equal(200, line.GetProperty("status").GetInt32());
        Assert.True(line.GetProperty("lan").GetBoolean());
    }

    // As the answer starts, the client's own address becomes a trusted proxy, and those never count as LAN.
    private sealed class ChangesNetworks : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, inner) =>
            {
                http.Response.OnStarting(() =>
                {
                    var options = http.RequestServices.GetRequiredService<HomePortOptions>();
                    options.Apply(AddressSnapshot.From(options.Compose, new AddressSettings { Saved = new AddressValues { TrustedProxyNetworks = ["192.168.0.50"] } }).Snapshot);
                    return Task.CompletedTask;
                });
                return inner(http);
            });
            next(app);
        };
    }
}
