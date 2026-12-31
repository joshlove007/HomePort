using System.Globalization;
using System.Net;
using System.Net.Sockets;
using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Tabs;

/// <summary>What <see cref="TabReachability"/> says about a tab's app; <see cref="Unknown"/> when it won't or can't ask.</summary>
internal enum Reachability
{
    Up,
    Down,
    Unknown,

    /// <summary>In maintenance, so off on purpose: people get the gate's maintenance page whatever the app answers.</summary>
    Off,

    /// <summary>Turned off on Admin &gt; Gate, so off on purpose too: the gate doesn't serve it.</summary>
    Disabled,
}

/// <summary>
/// "Is this tab's app answering?" for the portal. Chromium fires <c>load</c> for its own error page inside a
/// cross-origin frame, so a down app looks loaded; portal.js asks here after <c>load</c> and when a tab times out.
/// The address is the tab's stored one, and only an absolute http(s) address without URL variables: nothing the caller
/// sends (Host, cookies, the query) picks what is contacted. One HEAD, then a GET when HEAD isn't allowed or a proxy in
/// front says the app is down, <see cref="Timeout"/> in all, through the frame check's handler: no cookies, no proxy, no
/// redirects followed, never to loopback, link-local or metadata addresses. Any answer counts as up except a proxy's
/// 502, 503 or 504; a refusal or an unknown name is down. No answer in time is unknown, not down: a busy app may still
/// be on its way. An address it won't contact is unknown
/// (portal.js then offers a way out after a while); a certificate it doesn't trust still answered, so that's up.
/// Gated apps use the gate's own health check instead (unknown until its first check, and when it timed out).
/// Answers are kept <see cref="CacheFor"/> per tab, a tab is never probed more than once per <see cref="MinGap"/>
/// (Try again included), and each caller may start <see cref="ChecksPerMinute"/> checks a minute, counted in a window
/// shared by everyone that starts afresh each minute, for at most <see cref="MaxCallers"/> callers. Only up, down or
/// unknown ever comes out.
/// </summary>
internal sealed class TabReachability(FrameCheckSettings settings, GateConfig gate, GateHealth gateHealth, TimeProvider time)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    /// <summary>The least time between two real probes of one tab, whoever asks.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(5);

    public const int ChecksPerMinute = 20;

    /// <summary>Callers counted in one minute; past that, new callers wait for the next minute.</summary>
    public const int MaxCallers = 4096;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _sync = new();
    private readonly Dictionary<int, Answer> _answers = [];
    private readonly Dictionary<string, int> _counts = [];
    private DateTime _windowStart = DateTime.MinValue;

    private sealed record Answer(string Url, Task<Reachability> State, DateTime Started);

    /// <summary>
    /// Who a check counts against: a signed-in user by id; a guest by address, IPv6 by its /64 (what one household or
    /// host usually gets), so changing the low bits doesn't buy a new budget.
    /// </summary>
    public static string CallerKey(int? userId, IPAddress? address)
    {
        if (userId is { } id)
        {
            return "user:" + id.ToString(CultureInfo.InvariantCulture);
        }

        if (address is { IsIPv4MappedToIPv6: true })
        {
            address = address.MapToIPv4();
        }

        if (address?.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return "guest:" + new IPAddress(bytes) + "/64";
        }

        return "guest:" + address;
    }

    /// <summary>
    /// Whether tab <paramref name="tabId"/>'s app at <paramref name="app"/> answers; null when <paramref name="caller"/>
    /// already started their share of checks this minute. <paramref name="fresh"/> (Try again) skips a kept answer once
    /// it is <see cref="MinGap"/> old.
    /// </summary>
    public async Task<Reachability?> CheckAsync(int tabId, Uri app, string caller, bool fresh, CancellationToken cancellationToken)
    {
        if (gate.Match(new HostString(app.HostName())) is { } route)
        {
            return FromGate(gateHealth.Status(route.Id));
        }

        var url = app.AbsoluteUri;
        var now = time.GetUtcNow().UtcDateTime;
        Task<Reachability> answer;
        lock (_sync)
        {
            var kept = _answers.TryGetValue(tabId, out var found) && found.Url == url ? found : null;
            if (kept is not null && (now - kept.Started < MinGap || (!fresh && now - kept.Started < CacheFor)))
            {
                answer = kept.State;
            }
            else if (!TryStart(caller, now))
            {
                return null;
            }
            else
            {
                // Shared by everyone asking meanwhile, so it runs on its own budget rather than the first caller's request.
                answer = Task.Run(() => ProbeAsync(app), CancellationToken.None);
                _answers[tabId] = new Answer(url, answer, now);
            }
        }

        return await answer.WaitAsync(cancellationToken);
    }

    /// <summary>The gate's own check of an app in these words: unknown before the first one, and when it timed out.</summary>
    public static Reachability FromGate(GateBackendStatus? status) => status switch
    {
        { Up: true } => Reachability.Up,
        { Problem: GateHealth.TimedOut } => Reachability.Unknown,
        { } => Reachability.Down,
        null => Reachability.Unknown,
    };

    /// <summary>The state the menu shows for a gated app: off while it's turned off or in maintenance, else the gate's own check.</summary>
    public static Reachability ForMenu(GateRoute route, GateHealth health) =>
        route.Disabled ? Reachability.Disabled : route.Maintenance ? Reachability.Off : FromGate(health.Status(route.Id));

    private async Task<Reachability> ProbeAsync(Uri app)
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
            return status is { } code && IsGatewayFailure(code) ? Reachability.Down : Reachability.Up;
        }
        catch (Exception exception) when (FrameCheck.IsBlockedAddress(exception))
        {
            return Reachability.Unknown;
        }
        catch (HttpRequestException) when (certificateRefused)
        {
            return Reachability.Up;
        }
        // No answer within the time allowed isn't proof the app is gone: a busy one may still be on its way.
        catch (OperationCanceledException)
        {
            return Reachability.Unknown;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return Reachability.Down;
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

    /// <summary>
    /// Counts a check for <paramref name="caller"/>; false when they already had their share this minute, or when the
    /// minute already counts <see cref="MaxCallers"/> others. Under <see cref="_sync"/>; O(1) apart from the reset.
    /// </summary>
    private bool TryStart(string caller, DateTime now)
    {
        if (now - _windowStart >= Window || now < _windowStart)
        {
            _counts.Clear();
            _windowStart = now;
        }

        var count = _counts.GetValueOrDefault(caller);
        if (count >= ChecksPerMinute || (count == 0 && _counts.Count >= MaxCallers))
        {
            return false;
        }

        _counts[caller] = count + 1;
        return true;
    }
}