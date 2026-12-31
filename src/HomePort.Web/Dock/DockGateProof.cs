using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;

namespace HomePort.Web.Dock;

/// <summary>The host-bound, single-use public proof for gated docking (Dock 1.2 §13.7).</summary>
internal sealed class DockGateProof(TimeProvider time)
{
    public const string PathPrefix = "/.homeport/dock-proof/";
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, (string Host, DateTimeOffset Expires)> _pending = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time;

    public async Task<DockProof> CheckAsync(Uri app, DockFetchSettings settings, CancellationToken cancellationToken)
    {
        foreach (var entry in _pending.Where(entry => entry.Value.Expires < _time.GetUtcNow()))
        {
            _pending.TryRemove(entry.Key, out _);
        }

        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var host = GateSettings.NormalizeHostName(app.HostName());
        _pending[nonce] = (host, _time.GetUtcNow().Add(settings.Timeout));
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(settings.Timeout);
            using var http = new HttpClient(settings.CreateHandler(false, () => { })) { Timeout = settings.Timeout };
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(app, PathPrefix + nonce));
            request.Headers.UserAgent.ParseAdd("HomePort");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token);
            if ((int)response.StatusCode is 502 or 503 or 504)
            {
                return DockProof.Inconclusive;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > 128)
            {
                return DockProof.Different;
            }

            using var stream = await response.Content.ReadAsStreamAsync(budget.Token);
            var bytes = new byte[129];
            var read = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: budget.Token);
            return read == 64 && Encoding.ASCII.GetString(bytes, 0, read) == Answer(host, nonce) ? DockProof.Passed : DockProof.Different;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DockProof.Inconclusive;
        }
        finally
        {
            _pending.TryRemove(nonce, out _);
        }
    }

    public static async Task AnswerAsync(HttpContext http, GateRoute route, string nonce)
    {
        http.Response.Headers.CacheControl = "no-store";
        var proof = http.RequestServices.GetRequiredService<DockGateProof>();
        if (!HttpMethods.IsGet(http.Request.Method) || !http.Request.IsHttps || http.Request.Host.Port is not null and not 443 ||
            nonce.Length != 32 || nonce.Any(c => !char.IsAsciiHexDigitLower(c)) ||
            !proof._pending.TryGetValue(nonce, out var pending) || pending.Expires < proof._time.GetUtcNow() ||
            pending.Host != route.Host || pending.Host != GateSettings.NormalizeHostName(http.Request.HostName()) ||
            !proof._pending.TryRemove(new KeyValuePair<string, (string Host, DateTimeOffset Expires)>(nonce, pending)))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        http.Response.ContentType = "text/plain; charset=utf-8";
        await http.Response.WriteAsync(proof.Answer(route.Host, nonce), http.RequestAborted);
    }

    private string Answer(string host, string nonce) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(host + "\n" + nonce)));
}

internal enum DockProof { Passed, Different, Inconclusive }
