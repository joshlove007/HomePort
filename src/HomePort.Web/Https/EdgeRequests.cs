using System.Net;
using HomePort.Web.AdminApi;
using HomePort.Web.Certificates;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Diagnostics;

namespace HomePort.Web.Https;

/// <summary>
/// Requests on HomePort's own outside ports, before anything else sees them (docs/https.md, "The address HomePort sees").
/// Nobody in front of these ports is believed: what a request says about who sent it is dropped, and the visitor's address is
/// the connection's own or unknown. A <c>Host</c> that isn't HomePort's gets a 404 on every connection, whatever name it was
/// set up with, since browsers use one HTTP/2 connection for several names.
/// </summary>
internal static class EdgeRequests
{
    private const string LocalItem = "homeport:edge-local";
    private const string WhyItem = "homeport:edge-unknown-peer";
    private const string PeerItem = "homeport:edge-peer";

    public static void UseEdgeRequests(this WebApplication app)
    {
        var services = app.Services;
        var listeners = services.GetRequiredService<EdgeListeners>();
        var networks = services.GetRequiredService<HostNetworks>();
        var names = services.GetRequiredService<EdgeNames>();
        var visitors = services.GetRequiredService<SeenVisitors>();
        var options = services.GetRequiredService<HomePortOptions>();
        app.Use(async (http, next) =>
        {
            if (http.Features.Get<EdgeConnection>() is not { } edge)
            {
                await next(http);
                return;
            }

            StripForwarded(http.Request.Headers);
            if (!edge.TakeRequest())
            {
                http.Response.Headers.RetryAfter = "10";
                await AnswerAsync(http, StatusCodes.Status429TooManyRequests, "Too many requests\n");
                return;
            }

            var settings = listeners.Settings;
            var peer = http.Connection.RemoteIpAddress;
            var (client, why) = networks.Client(peer, settings.Bound, options.Address.Networks);
            http.Connection.RemoteIpAddress = client;
            (http.Items[PeerItem], http.Items[WhyItem]) = (peer, why);
            var host = GateSettings.NormalizeHostName(http.Request.Host.Host ?? string.Empty);
            if (edge.IsRedirect)
            {
                visitors.Add(Describe(http));
                await (names.IsServed(host)
                    ? AnswerAsync(http, StatusCodes.Status503ServiceUnavailable, "HomePort is testing https here. This port doesn't send anyone to it yet.\n")
                    : AnswerAsync(http, StatusCodes.Status404NotFound, "Not found\n"));
                return;
            }

            if (!names.IsServed(host))
            {
                if (names.IsKnown(host) && http.Request.Path.StartsWithSegments(WildcardProbe.PathPrefix.TrimEnd('/')))
                {
                    await next(http);
                    return;
                }

                if (!IsHomeAddress(host) || client is null || !SetupOptions.IsLocal(client))
                {
                    await AnswerAsync(http, StatusCodes.Status404NotFound, "Not found\n");
                    return;
                }

                http.Items[LocalItem] = true;
            }

            visitors.Add(Describe(http));
            await next(http);
        });
    }

    /// <summary>On the other door, the http port: notes who came, once it's known who a trusted proxy forwarded.</summary>
    public static void UseVisitorLog(this WebApplication app)
    {
        var listeners = app.Services.GetRequiredService<EdgeListeners>();
        var visitors = app.Services.GetRequiredService<SeenVisitors>();
        app.Use((http, next) =>
        {
            if (listeners.Settings.State != HttpsState.Off && !Is(http) && !http.Request.Path.StartsWithSegments("/healthz"))
            {
                visitors.Add(Describe(http));
            }

            return next(http);
        });
    }

    /// <summary>The request came in on one of HomePort's own outside ports.</summary>
    public static bool Is(HttpContext http) => http.Features.Get<EdgeConnection>() is not null;

    /// <summary>
    /// Someone at home opened the server's own address, not a name. They get HomePort's own pages, also when the public name or
    /// its certificate doesn't work; apps are only at their names.
    /// </summary>
    public static bool IsLocal(HttpContext http) => http.Items.ContainsKey(LocalItem);

    /// <summary>Who HomePort takes this request to be from, and by which door it came.</summary>
    public static SeenVisitor Describe(HttpContext http)
    {
        var edge = http.Features.Get<EdgeConnection>();
        var client = edge is null ? GateRules.ClientAddress(http) : http.Connection.RemoteIpAddress;
        var peer = edge is null ? TrustedProxy.OriginalPeer(http) : http.Items.TryGetValue(PeerItem, out var value) ? value as IPAddress : null;
        var why = edge is not null ? http.Items.TryGetValue(WhyItem, out var reason) ? reason as UnknownPeer? : null
            : client is not null ? null
            : peer is null ? UnknownPeer.None : UnknownPeer.TrustedProxy;
        return new SeenVisitor(
            edge is null ? VisitorDoor.Http : edge.IsRedirect ? VisitorDoor.Redirect : VisitorDoor.Https,
            Text(peer), Text(client), client is not null && SetupOptions.IsLocal(HostNetworks.Plain(client)), why);
    }

    /// <summary>
    /// Whether this answer may tell the browser to use nothing but https here from now on. On HomePort's own https not while
    /// it's only tested: a browser remembers it, so going back would lock people out.
    /// </summary>
    public static bool MaySendHsts(HttpContext http) => !Is(http);

    private static bool IsHomeAddress(string host) =>
        IPAddress.TryParse(host.Trim('[', ']'), out var address) && !IPAddress.IsLoopback(address) && SetupOptions.IsLocal(HostNetworks.Plain(address));

    private static string? Text(IPAddress? address) => address is null ? null : HostNetworks.Plain(address).ToString();

    internal static void StripForwarded(IHeaderDictionary headers)
    {
        foreach (var name in headers.Keys.Where(IsForwarding).ToList())
        {
            headers.Remove(name);
        }
    }

    // The spelling with an underscore too: some apps read both as one.
    private static bool IsForwarding(string name)
    {
        var plain = name.Replace('_', '-');
        return plain.StartsWith("X-Forwarded", StringComparison.OrdinalIgnoreCase) || plain.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase) ||
               plain.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) || plain.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task AnswerAsync(HttpContext http, int status, string text)
    {
        http.Features.Get<IStatusCodePagesFeature>()?.Enabled = false;
        http.Response.StatusCode = status;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.ContentType = "text/plain; charset=utf-8";
        if (!HttpMethods.IsHead(http.Request.Method))
        {
            await http.Response.WriteAsync(text, http.RequestAborted);
        }
    }
}
