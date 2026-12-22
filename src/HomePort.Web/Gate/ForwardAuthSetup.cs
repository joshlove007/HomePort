using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.Net.Http.Headers;

namespace HomePort.Web.Gate;

/// <summary>
/// Forward auth for reverse proxies (<see cref="ForwardAuthEndpoints"/>) and the hosts it protects
/// (<see cref="GateSettings"/>), which the sign-in page may return people to. The built-in gate that proxies apps itself is in <c>Gate/Proxy</c>.
/// </summary>
internal static class ForwardAuthSetup
{
    /// <summary>Marks the forward-auth endpoints for <see cref="UseForwardAuth"/>.</summary>
    internal static readonly object Marker = new ForwardAuthEndpointMetadata();

    public static void AddHomePortForwardAuth(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<ForwardAuthCache>();
        builder.Services.AddSingleton<DatabaseVersion>();
        builder.Services.AddSingleton<HostNameLookups>();
        builder.SignInReturnHosts().Add(async (http, cancellationToken) =>
            (await http.RequestServices.GetRequiredService<SettingsStore>().GetAsync<GateSettings>(GateSettings.Section, cancellationToken)).Hosts);
    }

    /// <summary>
    /// Runs the forward-auth endpoints right here, ahead of authentication (call it just before <c>UseAuthentication</c>).
    /// A proxy calls them for every request a browser makes, so they resolve the caller themselves with a short cache
    /// (<see cref="ForwardAuthCaller"/>) instead of the per-request session checks, and the cookie handlers never get the
    /// chance to renew or delete a cookie on these answers (compatibility.md §A item 10). Routing has already picked the
    /// endpoint by now; forwarded headers have been applied.
    /// </summary>
    public static void UseForwardAuth(this WebApplication app) =>
        app.Use((context, next) =>
        {
            if (context.GetEndpoint() is not { RequestDelegate: { } handler } endpoint ||
                endpoint.Metadata.GetMetadata<ForwardAuthEndpointMetadata>() is null)
            {
                return next(context);
            }

            // A proxy reads the status code, not a status page.
            if (context.Features.Get<IStatusCodePagesFeature>() is { } statusPages)
            {
                statusPages.Enabled = false;
            }

            // Registered first, so it runs last: nothing that answers here sends a cookie, and no cache keeps the answer.
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.Remove(HeaderNames.SetCookie);
                context.Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
            return handler(context);
        });

    /// <summary>Whether <paramref name="endpoint"/> is one of the forward-auth endpoints.</summary>
    internal static bool IsForwardAuth(Endpoint? endpoint) => endpoint?.Metadata.GetMetadata<ForwardAuthEndpointMetadata>() is not null;

    private sealed class ForwardAuthEndpointMetadata;
}
