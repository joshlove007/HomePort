using System.Net;
using HomePort.Data;
using HomePort.Import;
using HomePort.Integrations;
using HomePort.Web.Address;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Bookmarks;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Homepage.Widgets.Calendar;
using HomePort.Web.Hosting;
using HomePort.Web.Mail;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.SelfService;
using HomePort.Web.Sso;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

/// <summary>Addresses whose host name has no ASCII form: refused where an address is saved, and harmless in one that's there already.</summary>
public sealed class HostNameTests(FrontDoorFixture fixture) : IClassFixture<FrontDoorFixture>
{
    private const string Invalid = "https://app-.bücher.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Theory]
    [InlineData("https://app.example.com/", "app.example.com", true)]
    [InlineData("https://bücher.example/", "xn--bcher-kva.example", true)]
    [InlineData("https://xn--bcher-kva.example/", "xn--bcher-kva.example", true)]
    [InlineData("http://my_nas:8080/", "my_nas", true)]
    [InlineData("https://app-.example.com/", "app-.example.com", true)]
    [InlineData("http://192.168.1.10/", "192.168.1.10", true)]
    [InlineData("http://[fe80::1]/", "fe80::1", true)]
    [InlineData("https://app-.bücher.example/", "app-.bücher.example", false)]
    [InlineData("https://-bücher.example/", "-bücher.example", false)]
    public void A_host_name_is_read_without_an_exception(string address, string name, bool valid)
    {
        var uri = new Uri(address);

        Assert.Equal((name, valid), (uri.HostName(), uri.HasValidHost()));
        Assert.Equal(valid, SecurityHeaders.TryNormalizeOrigin(address, out _));
    }

    [Theory]
    [InlineData("https://bücher.example", true)]
    [InlineData(Invalid, false)]
    public void Every_place_that_takes_an_address_checks_its_host_name(string address, bool allowed)
    {
        Assert.Equal(allowed, TabUrls.IsAddress(address));
        Assert.Equal(allowed, FrameCheck.IsCheckableUrl(address, out _));
        Assert.Equal(allowed, BookmarkRules.IsWebUrl(address));
        Assert.Equal(allowed, AddressRules.PublicUrl(address).Error is null);
        Assert.Equal(allowed, GateRules.CheckBackend(address, allowLocal: true).Error is null);
        Assert.Equal(allowed, IntegrationServer.Create(address) is not null);
        Assert.Equal(allowed, SecurityAlertNetwork.Problem(address, "webhook", allowLan: true) is null);
        Assert.Equal(allowed, OidcHttp.IsSecureUrl(address));
        Assert.Equal(allowed, SsoUrls.Parse(address) is not null);
        Assert.Equal(allowed, PasswordPortalSettings.ParseBase(address) is not null);
        Assert.Equal(allowed, IcalAddress.TryParse(address, out _, out _));
        Assert.Equal(allowed, MailSettings.ParseBase(address) is not null);
        Assert.Equal(allowed, AvatarHttp.IsAcceptableUrl(address, out _));
        Assert.Equal(allowed ? 1 : 0, DashboardImport.Parse($"- Links:\n    - One:\n        href: {address}\n").Links.Count);
        Assert.Equal(allowed, OrganizrImport.HasUsableHost(address));
    }

    [Theory]
    [InlineData(PortalMode.Full, Invalid + "/")]
    [InlineData(PortalMode.Full, "//app-.bücher.example/")]
    [InlineData(PortalMode.Full, "https://-bücher.example/")]
    [InlineData(PortalMode.FrontDoor, Invalid + "/")]
    public async Task A_saved_tab_with_such_an_address_shows_without_a_dot(string mode, string address)
    {
        await fixture.SetModeAsync(mode);
        await Factory.UpdateAsync(async db =>
        {
            await db.Tabs.Where(t => t.Name.StartsWith("Odd")).ExecuteDeleteAsync(Ct);
            db.Tabs.AddRange(
                new Tab { Name = "Odd frame", Url = address, Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User, Ping = true },
                new Tab { Name = "Odd window", Url = address, Type = TabType.NewWindow, Enabled = true, GroupId = GroupLevels.User, Ping = true },
                new Tab { Name = "Odd local", LocalUrl = address, Type = TabType.Iframe, Enabled = true, GroupId = GroupLevels.User, Ping = true });
            await db.SaveChangesAsync(Ct);
        });
        await Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Ct);
        using var admin = await Factory.SignedInClientAsync(await Factory.AddUserAsync("hn-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin));

        foreach (var path in (string[])["/", "/admin", "/admin/tabs", "/admin/gate", "/account"])
        {
            using var answer = await admin.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.True(answer.StatusCode == HttpStatusCode.OK, $"{path}: {(int)answer.StatusCode}");
            var page = await answer.Content.ReadAsStringAsync(Ct);
            if (path == "/admin/tabs" || (path == "/" && mode == PortalMode.Full))
            {
                Assert.All(["Odd frame", "Odd window", "Odd local"], name => Assert.Contains(name, page, StringComparison.Ordinal));
            }
        }

        await Factory.UpdateAsync(db => db.Tabs.Where(t => t.Name.StartsWith("Odd")).ExecuteDeleteAsync(Ct));
    }

    [Fact]
    public void What_cant_be_read_about_one_tab_is_left_out()
    {
        var tab = new Tab { Id = 7, Name = "t" };

        Assert.Null(PortalMenu.Guarded<string>(tab, NullLogger.Instance, () => throw new UriFormatException()));
        Assert.Equal("up", PortalMenu.Guarded(tab, NullLogger.Instance, () => "up"));
        Assert.Throws<OperationCanceledException>(() => PortalMenu.Guarded<string>(tab, NullLogger.Instance, () => throw new OperationCanceledException()));
    }
}
