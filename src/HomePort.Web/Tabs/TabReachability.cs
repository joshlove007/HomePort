using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Tabs;

/// <summary>
/// "Is this tab's app answering?" for the portal. Chromium fires <c>load</c> for its own error page inside a
/// cross-origin frame, so a down app looks loaded; portal.js asks here after <c>load</c> and when a tab times out.
/// The address is always the tab's own (filled in for the caller), never one the caller sends. One HEAD, then a GET when
/// HEAD isn't allowed or a proxy in front says the app is down, <see cref="Timeout"/> in all, through the frame check's
/// handler: no cookies, no proxy, no redirects followed, never to loopback, link-local or metadata addresses. Any answer
/// counts as up except a proxy's 502, 503 or 504; no answer in time, a refusal or an unknown name is down. An address it
/// won't contact, or a certificate it doesn't trust, can't be judged and reads as up. Gated apps use the gate's own
/// health check instead. Answers are kept <see cref="CacheFor"/> per tab and address, and each caller may start
/// <see cref="ChecksPerMinute"/> checks a minute. Only up or down ever comes out.
/// </summary>
internal sealed class TabReachability(FrameCheckSettings settings, GateConfig gate, GateHealth gateHealth, TimeProvider time)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    public const int ChecksPerMinute = 20;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _sync = new();
    private readonly Dictionary<(int TabId, string Url), (Task<bool> Up, DateTime Expires)> _answers = [];
    private readonly Dictionary<string, Queue<DateTime>> _recent = [];

    /// <summary>
    /// Whether tab <paramref name="tabId"/>'s app at <paramref name="app"/> answers; null when <paramref name="caller"/>
    /// already started their share of checks this minute. <paramref name="fresh"/> (Try again) skips a kept answer.
    /// </summary>
    public async Task<bool?> IsUpAsync(int tabId, Uri app, string caller, bool fresh, CancellationToken cancellationToken)
    {
        if (gate.Match(new HostString(app.IdnHost)) is { } route)
        {
            return gateHealth.Status(route.Id)?.Up ?? true;
        }

        var key = (tabId, app.AbsoluteUri);
        var now = time.GetUtcNow().UtcDateTime;
        Task<bool> answer;
        lock (_sync)
        {
            if (!fresh && _answers.TryGetValue(key, out var kept) && kept.Expires > now)
            {
                answer = kept.Up;
            }
            else if (!TryStart(caller, now))
            {
                return null;
            }
            else
            {
                foreach (var stale in _answers.Where(entry => entry.Value.Expires <= now).Select(entry => entry.Key).ToList())
                {
                    _answers.Remove(stale);
                }

                // Shared by everyone asking meanwhile, so it runs on its own budget rather than the first caller's request.
                answer = Task.Run(() => ProbeAsync(app), CancellationToken.None);
                _answers[key] = (answer, now + CacheFor);
            }
        }

        return await answer.WaitAsync(cancellationToken);
    }

    private async Task<bool> ProbeAsync(Uri app)
    {
        var limit = settings.Timeout < Timeout ? settings.Timeout : Timeout;
        var certificateRefused = false;
        using var http = new HttpClient(settings.CreateHandler(() => certificateRefused = true)) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
        using var budget = new CancellationTokenSource(limit);
        try
        {
            var head = await StatusAsync(http, HttpMethod.Head, app, hangUpIsAnswer: true, budget.Token);
            var status = head is null or 405 or 501 || IsGatewayFailure(head.Value)
                ? await StatusAsync(http, HttpMethod.Get, app, hangUpIsAnswer: false, budget.Token)
                : head;
            return status is not { } code || !IsGatewayFailure(code);
        }
        catch (Exception exception) when (FrameCheck.IsBlockedAddress(exception))
        {
            return true;
        }
        catch (HttpRequestException) when (certificateRefused)
        {
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>The answer's status code; null for an app that hung up on a HEAD (some do), when <paramref name="hangUpIsAnswer"/>.</summary>
    private static async Task<int?> StatusAsync(HttpClient http, HttpMethod method, Uri app, bool hangUpIsAnswer, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, app);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return (int)response.StatusCode;
        }
        catch (HttpRequestException exception) when (hangUpIsAnswer && exception.HttpRequestError is HttpRequestError.ResponseEnded or HttpRequestError.InvalidResponse)
        {
            return null;
        }
    }

    /// <summary>Bad gateway, unavailable, gateway timeout: what a reverse proxy says when the app behind it is down.</summary>
    private static bool IsGatewayFailure(int status) => status is 502 or 503 or 504;

    /// <summary>Counts a check for <paramref name="caller"/>; false when they already had their share this minute. Under <see cref="_sync"/>.</summary>
    private bool TryStart(string caller, DateTime now)
    {
        if (_recent.Count > 1000)
        {
            foreach (var idle in _recent.Where(entry => entry.Value.Count == 0 || now - entry.Value.Last() >= Window).Select(entry => entry.Key).ToList())
            {
                _recent.Remove(idle);
            }
        }

        if (!_recent.TryGetValue(caller, out var recent))
        {
            _recent[caller] = recent = new Queue<DateTime>();
        }

        while (recent.TryPeek(out var oldest) && now - oldest >= Window)
        {
            recent.Dequeue();
        }

        if (recent.Count >= ChecksPerMinute)
        {
            return false;
        }

        recent.Enqueue(now);
        return true;
    }
}
