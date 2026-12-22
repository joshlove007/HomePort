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
        : Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal) ? GateSettings.NormalizeHostName(portal.IdnHost)
        : null;

    /// <summary>Whether a fresh name under <paramref name="domain"/> reaches this HomePort, and what was found, in words.</summary>
    public async Task<(bool Works, string Detail)> TestAsync(string domain, Uri portal, CancellationToken cancellationToken)
    {
        var name = $"hp-probe-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5))}.{domain}";
        var (nonce, secret) = pending.Start();
        var port = portal.IsDefaultPort ? string.Empty : $":{portal.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        try
        {
            using var response = await client.GetAsync(new Uri($"{portal.Scheme}://{name}{port}{PathPrefix}{nonce}"), cancellationToken);
            var body = response.IsSuccessStatusCode ? (await response.Content.ReadAsStringAsync(cancellationToken)).Trim() : null;
            return body == secret
                ? (true, $"Works: {name} reached this HomePort, so apps get addresses like {portal.Scheme}://jellyfin.{domain}{port}/.")
                : (false, $"Something answered for {name} (HTTP {(int)response.StatusCode}), but not this HomePort. Send *.{domain} to HomePort in your reverse proxy.");
        }
        catch (HttpRequestException exception) when (exception.InnerException is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain })
        {
            return (false, $"{name} doesn't resolve: there's no wildcard DNS record *.{domain} yet.");
        }
        catch (HttpRequestException exception) when (exception.InnerException is AuthenticationException)
        {
            return (false, $"{name} answered with a certificate that doesn't cover it: your reverse proxy needs a certificate for *.{domain}.");
        }
        catch (HttpRequestException exception) when (exception.InnerException is SocketException socket)
        {
            return (false, $"{name} resolves, but the connection failed ({socket.SocketErrorCode}): check that your reverse proxy listens for *.{domain}.");
        }
        catch (HttpRequestException)
        {
            return (false, $"{name} couldn't be reached.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, $"Nothing answered for {name} within {Timeout.TotalSeconds:0} seconds.");
        }
        finally
        {
            pending.Finish(nonce);
        }
    }
}

/// <summary>The probes under way: nonce and the secret HomePort answers for it, for a minute at most.</summary>
internal sealed class WildcardProbes(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, (string Secret, DateTimeOffset Expires)> _pending = new(StringComparer.Ordinal);

    public (string Nonce, string Secret) Start()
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
        _pending[nonce] = (secret, time.GetUtcNow().AddMinutes(1));
        return (nonce, secret);
    }

    public void Finish(string nonce) => _pending.TryRemove(nonce, out _);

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
}
