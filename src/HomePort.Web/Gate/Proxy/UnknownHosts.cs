using System.Collections.Frozen;
using System.Net;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Diagnostics;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// HomePort's own names (docs/gate.md "Unknown hosts"): <c>PublicUrl</c>'s host, <c>HomePort__AdditionalHosts</c> and
/// loopback. Behind a wildcard proxy rule every name under the domain reaches HomePort; one that is none of these and no
/// gated app's gets a plain 404 (or a redirect to <c>PublicUrl</c>), never HomePort's portal, sign-in page or cookies,
/// which on a foreign name would look like phishing and leave host-only cookies there. Requests that must work whatever
/// the host stay open: <c>/healthz</c>, <c>/healthz/ready</c>, <c>/metrics</c>, the wildcard probe and forward auth (a proxy calls it by an internal name, and
/// names the protected app in <c>X-Forwarded-Host</c>). Without a <c>PublicUrl</c> every host is HomePort's. The host is
/// always the request's <c>Host</c> header, never <c>X-Forwarded-Host</c> (see <see cref="TrustedProxy"/>).
/// </summary>
internal sealed partial class UnknownHosts
{
    private readonly string? _portalHost;
    private readonly FrozenSet<string> _additional;
    private readonly UnknownHostAnswer _answer;
    private readonly string? _home;
    private readonly ILogger<UnknownHosts> _logger;
    private int _warnedForwardedHost;

    public UnknownHosts(HomePortOptions options, ILogger<UnknownHosts> logger)
    {
        _logger = logger;
        _answer = Enum.IsDefined(options.UnknownHosts) ? options.UnknownHosts : UnknownHostAnswer.NotFound;
        if (Uri.TryCreate(options.PublicUrl, UriKind.Absolute, out var portal))
        {
            _portalHost = GateSettings.NormalizeHostName(portal.IdnHost);
            _home = portal.GetLeftPart(UriPartial.Authority) + "/";
        }

        var additional = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in options.AdditionalHosts)
        {
            var host = GateSettings.NormalizeHostName(entry ?? string.Empty);
            if (!IPAddress.TryParse(host.Trim('[', ']'), out _) && (host.StartsWith('*') || host.StartsWith('.') || !GateSettings.IsValid(host)))
            {
                throw new InvalidOperationException($"{HomePortOptions.SectionName}:AdditionalHosts must list host names like homeport-test.example.com (no scheme, port or wildcard), not \"{entry}\".");
            }

            additional.Add(host.Trim('[', ']'));
        }

        _additional = additional.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>Whether HomePort answers for <paramref name="host"/> itself (ignoring the port).</summary>
    public bool IsKnown(HostString host)
    {
        if (_portalHost is null || _answer == UnknownHostAnswer.Allow)
        {
            return true;
        }

        var name = GateSettings.NormalizeHostName(host.Host ?? string.Empty).Trim('[', ']');
        return name.Length > 0 && (name == _portalHost || _additional.Contains(name) || IsLoopback(name));
    }

    /// <summary>
    /// Answers a request for an unknown host and returns true, or returns false when HomePort may serve it: its host is
    /// known, or it is one of the requests that work on any host.
    /// </summary>
    public async Task<bool> RefuseAsync(HttpContext http)
    {
        if (IsKnown(http.Request.Host) || WorksOnAnyHost(http))
        {
            return false;
        }

        // A proxy that rewrites Host and names the browser's host only in X-Forwarded-Host worked before HomePort stopped
        // reading that header for its own pages. Say so once, since everything through that proxy now ends up here.
        if (TrustedProxy.ForwardedHost(http) is { } forwarded && Interlocked.Exchange(ref _warnedForwardedHost, 1) == 0)
        {
            LogForwardedHostIgnored(_logger, http.Request.Host.Value ?? string.Empty, forwarded);
        }

        if (http.Features.Get<IStatusCodePagesFeature>() is { } statusPages)
        {
            statusPages.Enabled = false;
        }

        var response = http.Response;
        response.Headers.CacheControl = "no-store";
        if (_answer == UnknownHostAnswer.Redirect && _home is not null)
        {
            response.StatusCode = StatusCodes.Status302Found;
            response.Headers.Location = _home;
            return true;
        }

        response.StatusCode = StatusCodes.Status404NotFound;
        response.ContentType = "text/plain; charset=utf-8";
        if (!HttpMethods.IsHead(http.Request.Method))
        {
            await response.WriteAsync("Not found\n", http.RequestAborted);
        }

        return true;
    }

    private static bool WorksOnAnyHost(HttpContext http)
    {
        // Exactly the health checks, the metrics (behind their token) and a probe (one nonce segment), not paths under
        // them that no endpoint answers. A monitor in the same Docker network calls these by an internal name.
        var path = http.Request.Path;
        return path.Equals(Health.HealthSetup.LivePath, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(Health.HealthSetup.ReadyPath, StringComparison.OrdinalIgnoreCase) ||
               path.Equals(Health.HomePortMetrics.Path, StringComparison.OrdinalIgnoreCase) ||
               (path.StartsWithSegments(WildcardProbe.PathPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase, out var nonce) &&
                nonce.Value is { Length: > 1 } rest && rest.IndexOf('/', 1) < 0) ||
               ForwardAuthSetup.IsForwardAuth(http.GetEndpoint());
    }

    /// <summary><c>localhost</c>, a name under <c>.localhost</c>, or a loopback address (the container's own healthcheck, an SSH tunnel).</summary>
    internal static bool IsLoopback(string name) =>
        name == "localhost" || name.EndsWith(".localhost", StringComparison.Ordinal) ||
        (IPAddress.TryParse(name, out var address) && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address));

    [LoggerMessage(EventId = 925, Level = LogLevel.Warning, Message =
        "Refused a request for the unknown host {Host}, which a trusted proxy sent with X-Forwarded-Host {ForwardedHost}. HomePort " +
        "goes by the Host header and only reads X-Forwarded-Host on the forward-auth endpoints: if the proxy rewrites Host, have " +
        "it pass the browser's Host on (nginx: proxy_set_header Host $host). This is only logged once.")]
    private static partial void LogForwardedHostIgnored(ILogger logger, string host, string forwardedHost);
}
