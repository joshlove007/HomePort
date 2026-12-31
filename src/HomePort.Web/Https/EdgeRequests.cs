using System.Net;
using HomePort.Web.AdminApi;
using HomePort.Web.Certificates;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Net.Http.Headers;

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

    /// <summary>
    /// What apps are told about a visitor HomePort doesn't know. Nothing, or the address of whatever hides them, is a private
    /// address to the app, and some let those in without signing in. This one is nobody's: it belonged to a relay service that
    /// was retired, and it isn't given out again (RFC 7526). Unlike the addresses for examples, software takes it for a public one.
    /// </summary>
    public static readonly IPAddress NobodysAddress = IPAddress.Parse("192.88.99.1");

    public static void UseEdgeRequests(this WebApplication app)
    {
        var services = app.Services;
        var listeners = services.GetRequiredService<EdgeListeners>();
        var networks = services.GetRequiredService<HostNetworks>();
        var names = services.GetRequiredService<EdgeNames>();
        var visitors = services.GetRequiredService<SeenVisitors>();
        var options = services.GetRequiredService<HomePortOptions>();
        var connections = services.GetRequiredService<OpenConnections>();
        app.Use((http, next) => connections.TrackAsync(http, next));
        app.Use(async (http, next) =>
        {
            if (http.Features.Get<EdgeConnection>() is not { } edge)
            {
                await next(http);
                return;
            }

            var forwards = SaysItForwards(http.Request.Headers);
            StripForwarded(http.Request.Headers);
            // Whatever answers, the last word before it goes out: an app's own header would have the browser insist on https too.
            http.Response.OnStarting(() =>
            {
                if (!IsSettled(http))
                {
                    http.Response.Headers.Remove(HeaderNames.StrictTransportSecurity);
                }

                return Task.CompletedTask;
            });
            if (!edge.TakeRequest())
            {
                http.Response.Headers.RetryAfter = "10";
                await AnswerAsync(http, StatusCodes.Status429TooManyRequests, "Too many requests\n");
                return;
            }

            var settings = listeners.Settings;
            var peer = http.Connection.RemoteIpAddress;
            var (client, why) = networks.Client(peer, settings, options.Address.Networks);
            if (forwards && client is not null && SetupOptions.IsLocal(client))
            {
                networks.NoteForwarder(client);
                (client, why) = (null, UnknownPeer.UnlistedProxy);
            }

            http.Connection.RemoteIpAddress = client;
            (http.Items[PeerItem], http.Items[WhyItem]) = (peer, why);
            var host = GateSettings.NormalizeHostName(http.Request.HostName());
            if (edge.IsRedirect)
            {
                Note();
                await RedirectAsync(http, settings, options, names.IsServed(host) ? host : null);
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

            Note();
            await next(http);

            // Not one that's still on its way while https is turned off.
            void Note()
            {
                if (settings.State != HttpsState.Off)
                {
                    visitors.Add(Describe(http));
                }
            }
        });
    }

    /// <summary>
    /// The visitor's address for an app behind HomePort: as HomePort sees it, or <see cref="NobodysAddress"/> when it can't
    /// know on its own https. Null only when the connection has none on the http port.
    /// </summary>
    public static IPAddress? ForApps(HttpContext http) => http.Connection.RemoteIpAddress is { } address ? HostNetworks.Plain(address) : Is(http) ? NobodysAddress : null;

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
    /// Whether HomePort tells the browser to use nothing but https here from now on. On its own https only at its own names,
    /// and only once that's settled (<see cref="IsSettled"/>).
    /// </summary>
    public static bool MaySendHsts(HttpContext http) =>
        !Is(http) || (IsSettled(http) && http.RequestServices.GetRequiredService<UnknownHosts>().IsOwnName(GateSettings.NormalizeHostName(http.Request.HostName())));

    /// <summary>
    /// Whether https is here to stay for the name asked for, so a browser may be told to insist on it, by HomePort or by an app: it's
    /// on, no change is waiting to be undone, and this connection has a valid certificate for the name that every browser
    /// trusts. A browser remembers it and doesn't let anyone past a bad certificate then.
    /// </summary>
    private static bool IsSettled(HttpContext http) =>
        !IsLocal(http) && http.RequestServices.GetRequiredService<EdgeListeners>().Settings.State == HttpsState.On &&
        !http.RequestServices.GetRequiredService<HomePortOptions>().Address.Waiting && HasCertificate(http) &&
        http.Features.Get<EdgeConnection>()?.Certificate?.Facts.Trust == CertificateTrust.Public;

    /// <summary>Whether this request came over https with a stored certificate that's valid now and covers the name asked for.</summary>
    public static bool HasCertificate(HttpContext http) =>
        http.Features.Get<EdgeConnection>() is { IsRedirect: false, Certificate.Facts: { } facts } &&
        CertificateChooser.IsValid(facts, http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime) &&
        CertificateNames.Covers(facts.Names, GateSettings.NormalizeHostName(http.Request.HostName()));

    /// <summary>For the audit entry of a sign-in at the server's own address: which one. It shows that this way in works (<see cref="HttpsReadiness"/>).</summary>
    public static string LocalNote(HttpContext http) =>
        IsLocal(http) && IPAddress.TryParse(http.Request.Host.Host.Trim('[', ']'), out var address) ? LocalNote(address) : string.Empty;

    /// <summary>What <see cref="LocalNote(HttpContext)"/> says about <paramref name="address"/>.</summary>
    public static string LocalNote(IPAddress address) => $" at={HostNetworks.Plain(address)}";

    // To the same place over https, where HomePort's public address has it. Not to be remembered, so going back works, and
    // only for a name that's HomePort's, so nobody can use it to send people elsewhere.
    private static Task RedirectAsync(HttpContext http, HttpsSettings settings, HomePortOptions options, string? host)
    {
        if (host is null)
        {
            return AnswerAsync(http, StatusCodes.Status404NotFound, "Not found\n");
        }

        if (settings.State != HttpsState.On)
        {
            return AnswerAsync(http, StatusCodes.Status503ServiceUnavailable, "HomePort is testing https here. This port doesn't send anyone to it yet.\n");
        }

        if (!Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal) || portal.Scheme != Uri.UriSchemeHttps)
        {
            return AnswerAsync(http, StatusCodes.Status503ServiceUnavailable, "HomePort's public address isn't an https one, so this port has nowhere to send anyone.\n");
        }

        http.Response.Headers.Location = UriHelper.BuildAbsolute(
            Uri.UriSchemeHttps, portal.IsDefaultPort ? new HostString(host) : new HostString(host, portal.Port), http.Request.PathBase, http.Request.Path, http.Request.QueryString);
        return AnswerAsync(http, StatusCodes.Status307TemporaryRedirect, "Use https\n");
    }

    private static bool IsHomeAddress(string host) =>
        IPAddress.TryParse(host.Trim('[', ']'), out var address) && !IPAddress.IsLoopback(address) && SetupOptions.IsLocal(HostNetworks.Plain(address));

    private static string? Text(IPAddress? address) => address is null ? null : HostNetworks.Plain(address).ToString();

    /// <summary>Whether whoever sent this says it's passing on someone else's request.</summary>
    private static bool SaysItForwards(IHeaderDictionary headers) => headers.Keys.Any(name => IsForwarding(name) || name.Equals("Via", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a request on the http port, which HomePort takes to be from <paramref name="client"/>, says it's passed on for
    /// someone else after all: by a proxy HomePort doesn't trust, or by another one in front of the trusted one.
    /// </summary>
    public static bool PassesOnSomeoneElse(HttpContext http, IPAddress client)
    {
        var headers = http.Request.Headers;
        if (!TrustedProxy.IsDirectPeer(http))
        {
            return SaysItForwards(headers);
        }

        // UseForwardedHeaders took the trusted proxy's own entry out: what's left came from whoever is in front of it.
        return headers.ContainsKey("X-Forwarded-For") || headers.Any(header => ForwardingNames.Contains(header.Key.Replace('_', '-')) &&
            !header.Key.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) &&
            !(IPAddress.TryParse(header.Value.ToString().Trim(), out var named) && HostNetworks.Plain(named).Equals(HostNetworks.Plain(client))));
    }

    internal static void StripForwarded(IHeaderDictionary headers)
    {
        foreach (var name in headers.Keys.Where(IsForwarding).ToList())
        {
            headers.Remove(name);
        }
    }

    private static readonly HashSet<string> ForwardingNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Forwarded", "X-Real-IP", "X-Client-IP", "X-Cluster-Client-IP", "True-Client-IP", "CF-Connecting-IP",
    };

    // The spelling with an underscore too: some apps read both as one.
    private static bool IsForwarding(string name)
    {
        var plain = name.Replace('_', '-');
        return plain.StartsWith("X-Forwarded", StringComparison.OrdinalIgnoreCase) || plain.StartsWith("X-Original-", StringComparison.OrdinalIgnoreCase) ||
               ForwardingNames.Contains(plain);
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
