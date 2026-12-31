using Microsoft.AspNetCore.Components;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// A layout for static server rendering only (PortalLayout, SignInLayout): it reads the request, which a live connection
/// doesn't have. The admin pages make the router interactive, and the portal pages are left out of its routes
/// ([ExcludeFromInteractiveRouting]), so a link to one is a full page load. Other ways of landing on a portal address in
/// the live connection (Back or Forward, a programmatic navigation, a connection resumed there) show the not-found page
/// in this layout instead; then the layout renders nothing and loads the address as a normal page.
/// </summary>
public abstract class StaticLayout : LayoutComponentBase
{
    /// <summary>The request; always there once the layout renders.</summary>
    [CascadingParameter]
    protected HttpContext HttpContext { get; set; } = default!;

    [Inject]
    private NavigationManager Navigation { get; set; } = default!;

    public override Task SetParametersAsync(ParameterView parameters)
    {
        // A live connection still supplies the cascading value, as null.
        if (parameters.GetValueOrDefault<HttpContext>(nameof(HttpContext)) is null)
        {
            // Not Refresh: when the page is gone before it can answer, Refresh logs that a minute later as an unhandled
            // error in the connection. This knows the browser just left.
            Navigation.NavigateTo(Navigation.Uri, forceLoad: true, replace: true);
            return Task.CompletedTask;
        }

        return base.SetParametersAsync(parameters);
    }
}
