using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Dock;

public sealed class DockGateTests
{
    private static readonly Uri Host = new("https://homepage.example.test/");
    private static readonly Uri App = new("https://ship.example.test/");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Gated_pairing_requires_every_setting_and_explicit_acknowledgement()
    {
        await using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", Host.ToString())] };
        var manifest = DockManifest.Parse(FakeDockApp.DefaultManifest.Replace("\"url\": \"/\"", "\"url\": \"/\", \"hostGate\": \"allowed\"", StringComparison.Ordinal), App.ToString().TrimEnd('/'), out _)!;
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Ct);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            db.GatedApps.Add(new GatedApp { Host = "ship.example.test", BackendUrl = "http://10.0.0.9", HostOnlyCookie = true });
            await db.SaveChangesAsync(Ct);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var info = await DockGate.ReadAsync(services, App, Host, Ct);
        Assert.True(info.Gated);
        Assert.Null(info.Problem);
        Assert.Contains("Acknowledge", DockGate.Refusal(info, manifest), StringComparison.Ordinal);
        Assert.Contains("not available yet", DockGate.Refusal(info, manifest, true), StringComparison.Ordinal);
        Assert.Contains("doesn't allow", DockGate.Refusal(info, DockManifest.Parse(FakeDockApp.DefaultManifest, manifest.Origin, out _)!, true), StringComparison.Ordinal);

        var entry = factory.Services.GetRequiredService<GateConfig>().Routes.Single();
        Assert.True(entry.HostOnlyCookie);
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = false, RetireLegacySessionCookie = true }, Ct);
        });
        Assert.Contains("Only for forward auth", (await DockGate.ReadAsync(services, App, Host, Ct)).Problem, StringComparison.Ordinal);
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true }, Ct);
        });
        Assert.Contains("legacy", (await DockGate.ReadAsync(services, App, Host, Ct)).Problem, StringComparison.Ordinal);
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(SigninSettings.Section, new SigninSettings { OrganizrCookieForwardAuthOnly = true, RetireLegacySessionCookie = true }, Ct);
            db.GatedApps.Single().PassPortalCookies = true;
            await db.SaveChangesAsync(Ct);
        });
        Assert.Contains("Pass the Organizr cookie", (await DockGate.ReadAsync(services, App, Host, Ct)).Problem, StringComparison.Ordinal);
        Assert.Contains("same site", (await DockGate.ReadAsync(services, App, new Uri("https://homepage.other.test"), Ct)).Problem, StringComparison.Ordinal);
    }
}
