using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Finds out whether apps can get subdomains of the app domain (docs/gate.md "HomePort bar and app addresses"): HomePort
/// asks for <c>&lt;scheme&gt;://hp-probe-&lt;random&gt;.&lt;app domain&gt;/.homeport/probe/&lt;nonce&gt;</c> and checks the
/// answer is its own (a secret only this instance knows for that nonce). That only works when a wildcard DNS record, a
/// certificate covering the name and a reverse proxy rule all send such names to HomePort. The certificate is checked
/// as any browser would; nothing is followed or sent along.
/// </summary>
internal sealed class WildcardProbe(HttpClient client, WildcardProbes pending)
{
    public const string PathPrefix = "/.homeport/probe/";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>The app domain in use: <c>gate.appDomain</c>, or HomePort's own host.</summary>
    public static string? AppDomain(GateSettings settings, string? publicUrl) =>
        settings.AppDomain is { Length: > 0 } domain ? GateSettings.NormalizeHostName(domain)
        : Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) ? GateSettings.NormalizeHostName(portal.HostName())
        : null;

    /// <summary>
    /// Whether a fresh name under <paramref name="domain"/> reaches this HomePort on the scheme and port of <paramref name="portal"/>
    /// (<see cref="GateConfig.AppsAt(Uri)"/>), and what was found, in words.
    /// </summary>
    public async Task<(bool Works, string Detail)> TestAsync(string domain, Uri portal, CancellationToken cancellationToken)
    {
        var name = $"hp-probe-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5))}.{domain}";
        var port = Port(portal);
        return await ProbeAsync(name, portal, cancellationToken) switch
        {
            (Found.Works, _) => (true, $"Works: {name} reached this HomePort, so apps get addresses like {portal.Scheme}://jellyfin.{domain}{port}/."),
            (Found.SomethingElse, var status) => (false, $"Something answered for {name} (HTTP {status}), but not this HomePort. Send *.{domain} to HomePort in your reverse proxy."),
            (Found.NoDns, _) => (false, $"{name} doesn't resolve: there's no wildcard DNS record *.{domain} yet."),
            (Found.Certificate, _) => (false, $"{name} answered with a certificate that doesn't cover it: your reverse proxy needs a certificate for *.{domain}."),
            (Found.Connection, var error) => (false, $"{name} resolves, but the connection failed ({error}): check that your reverse proxy listens for *.{domain}."),
            (Found.Timeout, _) => (false, $"Nothing answered for {name} within {Timeout.TotalSeconds:0} seconds."),
            _ => (false, $"{name} couldn't be reached."),
        };
    }

    /// <summary>
    /// Whether one exact name (an app's address, <c>jellyfin.example.com</c>) reaches this HomePort. A name with a reverse
    /// proxy rule or a DNS record of its own goes elsewhere even when the wildcard works, and HomePort can't see those
    /// rules, so it asks.
    /// </summary>
    public async Task<(bool Works, string Detail)> TestHostAsync(string host, Uri portal, CancellationToken cancellationToken) =>
        await ProbeAsync(host, portal, cancellationToken) switch
        {
            (Found.Works, _) => (true, $"{host} reaches this HomePort."),
            (Found.SomethingElse, _) =>
                (false, $"{host} is already used by something else on your network (a reverse proxy rule or DNS record of its own), so it doesn't reach HomePort."),
            (Found.Certificate, _) =>
                (false, $"{host} answered with a certificate that doesn't cover it: something else answers for that name (a reverse proxy rule of its own), or HomePort's certificate doesn't cover it."),
            (Found.NoDns, _) => (false, $"{host} doesn't resolve: there's no DNS record for it."),
            (Found.Connection, var error) => (false, $"{host} resolves, but the connection failed ({error})."),
            (Found.Timeout, _) => (false, $"Nothing answered for {host} within {Timeout.TotalSeconds:0} seconds."),
            _ => (false, $"{host} couldn't be reached."),
        };

    private enum Found { Works, SomethingElse, NoDns, Certificate, Connection, Timeout, Unreachable }

    /// <summary>Asks <paramref name="name"/> for a probe under way; the second value is the HTTP status or socket error, when there is one.</summary>
    private async Task<(Found Found, string Detail)> ProbeAsync(string name, Uri portal, CancellationToken cancellationToken)
    {
        var (nonce, secret) = pending.Start(name);
        try
        {
            using var response = await client.GetAsync(new Uri($"{portal.Scheme}://{name}{Port(portal)}{PathPrefix}{nonce}"), cancellationToken);
            var body = response.IsSuccessStatusCode ? (await response.Content.ReadAsStringAsync(cancellationToken)).Trim() : null;
            return body == secret ? (Found.Works, string.Empty) : (Found.SomethingElse, ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (HttpRequestException exception) when (exception.InnerException is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain })
        {
            return (Found.NoDns, string.Empty);
        }
        catch (HttpRequestException exception) when (exception.InnerException is AuthenticationException)
        {
            return (Found.Certificate, string.Empty);
        }
        catch (HttpRequestException exception) when (exception.InnerException is SocketException socket)
        {
            return (Found.Connection, socket.SocketErrorCode.ToString());
        }
        catch (HttpRequestException)
        {
            return (Found.Unreachable, string.Empty);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (Found.Timeout, string.Empty);
        }
        finally
        {
            pending.Finish(nonce);
        }
    }

    private static string Port(Uri portal) =>
        portal.IsDefaultPort ? string.Empty : $":{portal.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
}

/// <summary>The probes under way: nonce and the secret HomePort answers for it, for a minute at most.</summary>
internal sealed class WildcardProbes(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, (string Secret, DateTimeOffset Expires, string? Name)> _pending = new(StringComparer.Ordinal);

    /// <param name="name">The host that's asked, for HomePort's own https to answer to it meanwhile (<see cref="Https.EdgeNames"/>).</param>
    public (string Nonce, string Secret) Start(string? name = null)
    {
        foreach (var (key, value) in _pending)
        {
            if (value.Expires < time.GetUtcNow())
            {
                _pending.TryRemove(key, out _);
            }
        }

        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _pending[nonce] = (secret, time.GetUtcNow().AddMinutes(1), name is null ? null : GateSettings.NormalizeHostName(name));
        return (nonce, secret);
    }

    public void Finish(string nonce) => _pending.TryRemove(nonce, out _);

    /// <summary>Whether HomePort is asking <paramref name="name"/> (normalized) right now.</summary>
    public bool IsUnderWay(string name) => _pending.Values.Any(probe => probe.Name == name && probe.Expires >= time.GetUtcNow());

    /// <summary>The secret for a probe under way, or null.</summary>
    public string? SecretFor(string nonce) =>
        _pending.TryGetValue(nonce, out var entry) && entry.Expires >= time.GetUtcNow() ? entry.Secret : null;

    /// <summary><c>GET /.homeport/probe/{nonce}</c> on any host: the secret of a probe under way, else 404.</summary>
    public static void Map(IEndpointRouteBuilder app) =>
        app.MapGet(WildcardProbe.PathPrefix + "{nonce}", (string nonce, HttpContext http, WildcardProbes probes) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return probes.SecretFor(nonce) is { } secret ? Results.Text(secret, "text/plain") : Results.NotFound();
        });

    /// <summary>
    /// The same answer on a gated app's own host, which never reaches HomePort's endpoints (GateMiddleware), so an
    /// app's address can be checked again once it's on the gate.
    /// </summary>
    public static async Task AnswerAsync(HttpContext http, string nonce)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.RequestServices.GetRequiredService<WildcardProbes>().SecretFor(nonce) is { } secret)
        {
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync(secret, http.RequestAborted);
            return;
        }

        http.Response.StatusCode = StatusCodes.Status404NotFound;
    }
}
