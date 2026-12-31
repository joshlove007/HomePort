using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace HomePort.Web.Tabs;

public enum FrameVerdict
{
    /// <summary>Nothing in the answer stops a browser from showing the app inside HomePort.</summary>
    Allowed,

    /// <summary>The app (X-Frame-Options or CSP frame-ancestors) or the browser (mixed content) won't allow it.</summary>
    Blocked,

    /// <summary>The check couldn't tell: no answer, an address HomePort doesn't contact, a redirect to another site.</summary>
    Unknown,
}

/// <summary>
/// How checks reach apps: the overall time allowed and a new handler per check, given what to call when a certificate
/// is refused. Tests register their own (a stand-in app, or listeners on loopback).
/// </summary>
internal sealed record FrameCheckSettings(TimeSpan Timeout, Func<Action, HttpMessageHandler> CreateHandler)
{
    public static FrameCheckSettings Default { get; } =
        new(FrameCheck.Timeout, certificateRefused => FrameCheck.CreateHandler(FrameCheck.IsAllowedAddress, certificateRefused));
}

public sealed record FrameCheckResult(FrameVerdict Verdict, string Message)
{
    /// <summary>The tab would be a blank pane inside HomePort, so it should open in a new window instead.</summary>
    public bool SuggestNewWindow => Verdict == FrameVerdict.Blocked;

    /// <summary>The address itself can't be checked (not http(s), credentials in it, a variable without a value), so nothing was contacted.</summary>
    public bool InvalidAddress { get; init; }
}

/// <summary>
/// "Can this app be shown inside HomePort?" for the tab editor: one GET of the app's address, headers only, and a look
/// at <c>X-Frame-Options</c> and <c>Content-Security-Policy: frame-ancestors</c> against HomePort's own origin. It runs
/// for co-admins only and is kept narrow on purpose: no cookies or credentials, no proxy, a few seconds in all, at most
/// <see cref="MaxRedirects"/> redirects and only on the same host and scheme, and the connection itself refuses loopback,
/// link-local and cloud metadata addresses (<see cref="ConnectAsync"/> checks the address actually dialled, so DNS
/// can't sneak past it). Private LAN addresses are allowed: that's where most people's apps are. Every way of getting
/// no answer reads the same (<see cref="CouldNotTell"/>), and <see cref="FrameCheckGate"/> limits and audits the checks.
/// </summary>
internal sealed partial class FrameCheck(FrameCheckSettings settings, ILogger<FrameCheck> logger)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public const int MaxRedirects = 3;

    private const string BlockedMarker = "HomePort.FrameCheck.BlockedAddress";

    private static readonly IPNetwork[] BlockedNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("100.100.100.200/32"),
        IPNetwork.Parse("168.63.129.16/32"),
        IPNetwork.Parse("::/127"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
        IPNetwork.Parse("fd00:ec2::254/128"),
        IPNetwork.Parse("fd20:ce::254/128"),
    ];

    /// <summary>
    /// Checks <paramref name="url"/> as it would be framed by a page on <paramref name="portal"/> (HomePort's origin as
    /// the admin's browser sees it). Never throws for anything the app does.
    /// </summary>
    public async Task<FrameCheckResult> CheckAsync(string? url, Uri portal, CancellationToken cancellationToken)
    {
        if (!IsCheckableUrl(url, out var uri))
        {
            return NotCheckable;
        }

        var host = uri.HostName();
        var site = FetchSite(uri, portal);
        // Browsers make an exception for this computer's own addresses, so those aren't mixed content (and aren't contacted).
        if (portal.Scheme == Uri.UriSchemeHttps && uri.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(uri))
        {
            return MixedContent;
        }

        // A handler of its own for every check (they're few: FrameCheckGate allows 6 a minute each), so its certificate
        // callback can tell this check, and only this one, that a certificate was looked at and refused.
        var certificateRefused = false;
        using var http = new HttpClient(settings.CreateHandler(() => certificateRefused = true)) { Timeout = settings.Timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(settings.Timeout);
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                // As a browser asks for a page it's about to show in a frame: some apps (SHIP among them) answer a frame
                // and a window differently, refusing the window with X-Frame-Options.
                if (uri.Scheme == Uri.UriSchemeHttps)
                {
                    request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "iframe");
                    request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
                    site = LeastTrusted(site, FetchSite(uri, portal));
                    request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", site);
                }
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(uri, location);

                    // The browser would follow an https->http redirect inside an https portal and then refuse it.
                    if (portal.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(next))
                    {
                        return MixedContent;
                    }

                    // Only the same host and scheme: anything else isn't followed, and its address isn't repeated back.
                    if (!IsCheckableUrl(next.AbsoluteUri, out var checkedNext) ||
                        checkedNext.Scheme != uri.Scheme ||
                        !string.Equals(checkedNext.HostName(), host, StringComparison.OrdinalIgnoreCase))
                    {
                        return CouldNotTell;
                    }

                    uri = checkedNext;
                    continue;
                }

                return Evaluate(response, uri, portal);
            }

            return CouldNotTell;
        }
        // Timeouts, refusals, resets and addresses HomePort won't contact all read the same, so the check can't be used
        // to map which addresses and ports answer on the network.
        catch (Exception exception) when (IsBlockedAddress(exception))
        {
            return CouldNotTell;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CouldNotTell;
        }
        // Only a certificate that was looked at and refused says so; a port that doesn't speak TLS at all is just no answer.
        catch (HttpRequestException) when (certificateRefused)
        {
            return UntrustedCertificate;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            // The URL can carry a token, so only the host and the error's type are logged.
            LogUnreachable(logger, host, exception.GetType().Name);
            return CouldNotTell;
        }
    }

    /// <summary>An address that isn't http(s) or carries a user name or password: never contacted.</summary>
    internal static FrameCheckResult NotCheckable { get; } = new(FrameVerdict.Unknown,
        "Only http:// and https:// addresses without a user name or password can be checked.") { InvalidAddress = true };

    /// <summary>Every check that got no usable answer gives this, whatever the reason.</summary>
    internal static FrameCheckResult CouldNotTell { get; } = new(FrameVerdict.Unknown,
        "HomePort couldn't reach this address, so it can't tell whether the app can be shown inside it. Check the address; if the tab stays blank, open it in a new window.");

    internal static FrameCheckResult MixedContent { get; } = new(FrameVerdict.Blocked,
        "HomePort is on https, and browsers don't show an http:// page inside an https:// one. Use the app's https address, or open it in a new window.");

    internal static FrameCheckResult UntrustedCertificate { get; } = new(FrameVerdict.Unknown,
        "HomePort doesn't trust this app's https certificate, so it didn't check it. If your browser trusts the certificate, the tab may still work.");

    /// <summary>What the answer's headers say about being framed by <paramref name="portal"/>.</summary>
    internal static FrameCheckResult Evaluate(HttpResponseMessage response, Uri app, Uri portal)
    {
        var host = app.HostName();
        var portalOrigin = Origin(portal);
        var policies = response.Headers.TryGetValues("Content-Security-Policy", out var csp) ? csp.ToList() : [];

        // CSP frame-ancestors wins over X-Frame-Options when both are there, as in browsers.
        if (FrameAncestors(policies) is { Count: > 0 } ancestorLists)
        {
            foreach (var sources in ancestorLists)
            {
                if (!SourcesAllow(sources, app, portal))
                {
                    return new(FrameVerdict.Blocked, sources.Count == 0 || sources.All(s => s.Equals("'none'", StringComparison.OrdinalIgnoreCase))
                        ? $"{host} tells browsers never to show it inside another page (Content-Security-Policy: frame-ancestors 'none')."
                        : $"{host} only lets the sites its Content-Security-Policy names (frame-ancestors) show it, and {portalOrigin} isn't one of them.");
                }
            }

            return new(FrameVerdict.Allowed, $"{host} allows {portalOrigin} to show it (Content-Security-Policy: frame-ancestors).");
        }

        var frameOptions = response.Headers.TryGetValues("X-Frame-Options", out var values)
            ? values.SelectMany(v => v.Split(',')).Select(v => v.Trim().ToUpperInvariant()).ToList()
            : [];
        if (frameOptions.Contains("DENY"))
        {
            return new(FrameVerdict.Blocked, $"{host} tells browsers never to show it inside another page (X-Frame-Options: DENY).");
        }

        if (frameOptions.Contains("SAMEORIGIN") && !SameOrigin(app, portal))
        {
            return new(FrameVerdict.Blocked,
                $"{host} only lets pages on its own address show it (X-Frame-Options: SAMEORIGIN), and HomePort is on {portalOrigin}.");
        }

        return new(FrameVerdict.Allowed, $"{host} doesn't stop HomePort from showing it.");
    }

    /// <summary>The source list of each policy's first <c>frame-ancestors</c> directive (policies may share a header, comma-separated).</summary>
    internal static List<List<string>> FrameAncestors(IEnumerable<string> headerValues)
    {
        var lists = new List<List<string>>();
        foreach (var policy in headerValues.SelectMany(v => v.Split(',')))
        {
            foreach (var directive in policy.Split(';'))
            {
                var tokens = directive.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length > 0 && tokens[0].Equals("frame-ancestors", StringComparison.OrdinalIgnoreCase))
                {
                    lists.Add([.. tokens.Skip(1)]);
                    break;
                }
            }
        }

        return lists;
    }

    /// <summary>Whether a <c>frame-ancestors</c> source list lets a page on <paramref name="portal"/> frame <paramref name="app"/>.</summary>
    internal static bool SourcesAllow(IReadOnlyList<string> sources, Uri app, Uri portal)
    {
        var portalIsWeb = portal.Scheme is "http" or "https";
        foreach (var source in sources)
        {
            var lower = source.ToLowerInvariant();
            if (lower == "*" ? portalIsWeb
                : lower == "'self'" ? SameOrigin(app, portal)
                : lower.EndsWith(':') ? SchemeMatches(lower[..^1], portal.Scheme)
                : HostSourceMatches(lower, app, portal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HostSourceMatches(string source, Uri app, Uri portal)
    {
        var match = HostSource().Match(source);
        if (!match.Success)
        {
            return false;
        }

        var scheme = match.Groups["scheme"].Value;
        if (scheme.Length == 0)
        {
            scheme = app.Scheme;
        }

        if (!SchemeMatches(scheme, portal.Scheme))
        {
            return false;
        }

        var host = match.Groups["host"].Value;
        var portalHost = portal.HostName().ToLowerInvariant();
        var hostMatches = host == "*" ||
            (host.StartsWith("*.", StringComparison.Ordinal)
                ? portalHost.EndsWith(host[1..], StringComparison.Ordinal)
                : portalHost == host);
        var port = match.Groups["port"].Value;
        return hostMatches && (port == "*" || (port.Length == 0 ? portal.IsDefaultPort : port == portal.Port.ToString(CultureInfo.InvariantCulture)) ||
            UpgradedPort(scheme, port, portal));
    }

    /// <summary>CSP3's secure upgrade for ports: an http source on port 80 also matches an https:// page on 443 (<c>http://host:80</c> allows <c>https://host</c>).</summary>
    private static bool UpgradedPort(string sourceScheme, string sourcePort, Uri portal) =>
        sourceScheme == Uri.UriSchemeHttp && sourcePort == "80" && portal.Scheme == Uri.UriSchemeHttps && portal.Port == 443;

    /// <summary>A source's scheme also allows its secure upgrade (http: allows https).</summary>
    private static bool SchemeMatches(string sourceScheme, string portalScheme) =>
        sourceScheme == portalScheme || (sourceScheme == "http" && portalScheme == "https");

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme == b.Scheme && a.Port == b.Port && string.Equals(a.HostName(), b.HostName(), StringComparison.OrdinalIgnoreCase);

    private static string FetchSite(Uri app, Uri portal) => SameOrigin(app, portal) ? "same-origin"
        : Dock.DockSites.SameSite(app, portal) ? "same-site" : "cross-site";

    private static string LeastTrusted(string a, string b) =>
        a == "cross-site" || b == "cross-site" ? "cross-site" : a == "same-site" || b == "same-site" ? "same-site" : "same-origin";

    private static string Origin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    /// <summary>
    /// The hosts browsers treat as this computer and allow as http:// inside an https:// page: localhost, *.localhost and
    /// loopback addresses (portal.js keeps the same list).
    /// </summary>
    internal static bool IsLoopbackHost(Uri uri) =>
        uri.IsLoopback || uri.HostName().EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    /// <summary>An absolute http(s) URL with a valid host name, without user name or password.</summary>
    internal static bool IsCheckableUrl(string? url, out Uri uri)
    {
        if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed) &&
            (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps) &&
            string.IsNullOrEmpty(parsed.UserInfo) && parsed.HasValidHost())
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    /// <summary>Whether the check may connect to <paramref name="address"/>: not loopback, link-local, multicast or a cloud metadata address.</summary>
    internal static bool IsAllowedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return !IPAddress.IsLoopback(address) && !BlockedNetworks.Any(network => network.Contains(address));
    }

    /// <summary>
    /// A handler for one check: connections go through <see cref="ConnectAsync"/> (only allowed addresses) and are
    /// never pooled. No cookies, no proxy (it would hide the real address), no automatic redirects. Certificates are
    /// validated as usual (the request carries the whole address, which can hold a token);
    /// <paramref name="certificateRefused"/> is called when one was looked at and refused.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler(Func<IPAddress, bool> allowAddress, Action certificateRefused)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = (context, cancellationToken) => ConnectAsync(context, allowAddress, cancellationToken),
            ConnectTimeout = Timeout,
            PooledConnectionLifetime = TimeSpan.Zero,
            UseCookies = false,
            UseProxy = false,
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, errors) =>
        {
            if (errors != SslPolicyErrors.None)
            {
                certificateRefused();
            }

            return errors == SslPolicyErrors.None;
        };
        return handler;
    }

    /// <summary>The <see cref="SocketsHttpHandler.ConnectCallback"/>: resolves the host and connects only to allowed addresses.</summary>
    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, Func<IPAddress, bool> allowAddress, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        var usable = addresses.Where(allowAddress).ToArray();
        if (usable.Length == 0)
        {
            throw new IOException("The address isn't one HomePort contacts for a frame check.") { Data = { [BlockedMarker] = true } };
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(usable, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Whether <paramref name="exception"/> comes from <see cref="ConnectAsync"/> refusing the address.</summary>
    internal static bool IsBlockedAddress(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.Data.Contains(BlockedMarker))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^(?:(?<scheme>[a-z][a-z0-9+.-]*)://)?(?<host>\*|(?:\*\.)?[a-z0-9-]+(?:\.[a-z0-9-]+)*|\[[0-9a-f:.]+\])(?::(?<port>\d+|\*))?(?:/.*)?$")]
    private static partial Regex HostSource();

    [LoggerMessage(EventId = 1400, Level = LogLevel.Warning, Message = "Frame check of {Host} couldn't reach it ({Error})")]
    private static partial void LogUnreachable(ILogger logger, string host, string error);
}
