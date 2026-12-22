using System.Reflection;
using System.Security.Claims;
using HomePort.Web.Components;
using HomePort.Web.Components.Layout;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

/// <summary>
/// The admin pages make the router interactive. That router doesn't know the portal pages, so an address it lands on
/// without a link click (Back to a portal address, a programmatic navigation, a connection resumed there) gets the
/// not-found page in PortalLayout, inside the live connection where there is no request.
/// </summary>
public sealed class PortalLayoutLiveTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public PortalLayoutLiveTests(HomePortFactory factory) => _factory = factory;

    [Theory]
    [InlineData("/")]
    [InlineData("/account")]
    [InlineData("/signin/invite")]
    [InlineData("/no-such-page")]
    public async Task A_static_layout_in_a_live_connection_loads_the_address_as_a_normal_page(string path)
    {
        var (exception, html) = await RenderRoutesWithoutRequestAsync(path);

        // Outside a browser, NavigationManager reports the full page load it was asked for as a NavigationException.
        var navigation = Assert.IsType<NavigationException>(exception);
        Assert.Equal($"http://localhost{path}", navigation.Location);
        Assert.Null(html);
    }

    [Fact]
    public void Pages_in_a_static_layout_are_left_out_of_interactive_routing()
    {
        var pages = typeof(Routes).Assembly.GetExportedTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type) && type.IsDefined(typeof(RouteAttribute), inherit: false))
            .Where(type => typeof(StaticLayout).IsAssignableFrom(type.GetCustomAttribute<LayoutAttribute>()?.LayoutType ?? typeof(PortalLayout)))
            .ToList();

        Assert.Contains(typeof(HomePort.Web.Components.Portal.Home), pages);
        Assert.Contains(typeof(HomePort.Web.Plugins.Invites.RedeemInvite), pages);
        Assert.All(pages, page => Assert.True(
            page.IsDefined(typeof(ExcludeFromInteractiveRoutingAttribute), inherit: true),
            $"{page.FullName} needs @attribute [ExcludeFromInteractiveRouting], so a link to it from an admin page is a full page load."));
    }

    // Routes as the interactive router renders it: no request to cascade, routing from its own route table.
    private async Task<(Exception? Exception, string? Html)> RenderRoutesWithoutRequestAsync(string path)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        ((IHostEnvironmentNavigationManager)services.GetRequiredService<NavigationManager>()).Initialize("http://localhost/", $"http://localhost{path}");
        ((IHostEnvironmentAuthenticationStateProvider)services.GetRequiredService<AuthenticationStateProvider>())
            .SetAuthenticationState(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))));
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var output = await renderer.RenderComponentAsync<Routes>();
                await output.QuiescenceTask;
                return ((Exception?)null, (string?)output.ToHtmlString());
            }
            catch (Exception exception)
            {
                return (exception, null);
            }
        });
    }
}
