using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations.Emby;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Homepage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

/// <summary>The widget panel at the top of a widget's settings page, and the widget statuses it and the Homepage page show.</summary>
public sealed class WidgetPlacementTests : IDisposable
{
    private readonly HomePortFactory _factory = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Each_widget_settings_page_has_one_refresh_field()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("placement-refresh", GroupLevels.Admin));

        foreach (var page in AdminNav.HomepageSettings(AdminNav.Items))
        {
            using var response = await client.GetAsync(new Uri(page.Href, UriKind.Relative), Ct);
            var html = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // The panel's refresh fields, and every refresh field on the page (the panel's included).
            var panel = Regex.Count(html, "aria-label=\"Refresh [^\"]* every\"");
            var all = Regex.Count(html, ">Refresh[^<]*</label>");
            if (page.EditsRefresh)
            {
                Assert.True(panel == 0, $"{page.Href} has its own refresh field, but the panel shows one too");
                Assert.True(all > 0, $"{page.Href} is marked EditsRefresh but shows no refresh field of its own");
            }
            else
            {
                Assert.True(all == panel, $"{page.Href} shows its own refresh field: mark it [AdminNav(EditsRefresh = true)]");
            }
        }
    }

    [Fact]
    public async Task Saving_emby_settings_keeps_the_refresh_interval_set_on_the_admin_pages()
    {
        await _factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(EmbySettings.Section, new Dictionary<string, JsonNode?> { ["streams"] = true, ["refreshMs"] = 30_000 }, Ct);
            var typed = await settings.GetAsync<EmbySettings>(EmbySettings.Section, Ct);
            typed.Recent = true;
            await settings.SaveAsync(EmbySettings.Section, typed, Ct);

            var saved = await settings.GetAsync<Dictionary<string, JsonNode?>>(EmbySettings.Section, Ct);
            Assert.Equal(30_000, saved["refreshMs"]!.GetValue<int>());
            Assert.True(saved["recent"]!.GetValue<bool>());
        });
    }

    [Fact]
    public async Task Speedtest_through_the_plugin_counts_as_set_up_for_a_caller_the_plugin_lets_in()
    {
        var coAdmin = await _factory.AddUserAsync("placement-speedtest", GroupLevels.CoAdmin);
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "speedtest", Enabled = true, Order = 1 });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync("speedtest",
                new Dictionary<string, JsonNode?> { ["enabled"] = true, ["menuGroupId"] = GroupLevels.CoAdmin }, Ct);
        });

        Assert.Equal(AdminStatus.Ok, await SpeedtestStatusAsync(Principal(coAdmin)));
        Assert.Equal(AdminStatus.NeedsSetup, await SpeedtestStatusAsync(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [Fact]
    public async Task The_panel_reloads_its_status_when_the_settings_page_saves()
    {
        var coAdmin = await _factory.AddUserAsync("placement-reload", GroupLevels.CoAdmin);
        using var signedIn = await _factory.SignedInClientAsync(coAdmin);
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == coAdmin.Id, Ct));
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "pihole", Enabled = true, Order = 1 });
            await db.SaveChangesAsync();
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        // As for a request: MudBlazor's components ask the navigation manager where they are.
        ((IHostEnvironmentNavigationManager)scope.ServiceProvider.GetRequiredService<NavigationManager>())
            .Initialize("http://localhost/", "http://localhost/admin/homepage/pihole");
        await using var renderer = new HtmlRenderer(scope.ServiceProvider, NullLoggerFactory.Instance);
        var auth = Task.FromResult(new AuthenticationState(Sessions.CreatePrincipal(coAdmin.Id, coAdmin.Username, coAdmin.GroupId, session.Id)));

        var output = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<CascadingValue<Task<AuthenticationState>>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = auth,
                ["ChildContent"] = (RenderFragment)(builder =>
                {
                    builder.OpenComponent<WidgetPlacement>(0);
                    builder.AddComponentParameter(1, nameof(WidgetPlacement.SettingsPage), "/admin/homepage/pihole");
                    builder.CloseComponent();
                }),
            })));
        Assert.Contains("Needs setup", await renderer.Dispatcher.InvokeAsync(output.ToHtmlString), StringComparison.Ordinal);

        // What the Pi-hole page's Save does: store the settings, then say so.
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.pihole",
            new Dictionary<string, JsonNode?> { ["url"] = "http://pi.hole.test" }, Ct));
        scope.ServiceProvider.GetRequiredService<AdminChanges>().Raise(new object());

        // The page redraws on its own once told; the limit only turns a page that never does into a failure.
        var html = string.Empty;
        var until = DateTime.UtcNow.AddMinutes(2);
        while (!html.Contains("Not checked yet", StringComparison.Ordinal) && DateTime.UtcNow < until)
        {
            await Task.Delay(50, Ct);
            html = await renderer.Dispatcher.InvokeAsync(output.ToHtmlString);
        }

        Assert.Contains("Not checked yet", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Needs setup", html, StringComparison.Ordinal);
    }

    private async Task<AdminStatus> SpeedtestStatusAsync(ClaimsPrincipal caller)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var rows = await HomepageWidgetRows.LoadAsync(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<HomepageWidgets>(), caller,
            widget => widget.Type == "speedtest");
        return Assert.Single(rows).Status;
    }

    private static ClaimsPrincipal Principal(User user) => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, user.Username),
            new Claim(HomePortClaims.UserId, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim(HomePortClaims.GroupId, user.GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ], "test"));
}
