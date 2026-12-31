using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Certificates;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace HomePort.Web.Https;

/// <summary>What the outside ports are doing.</summary>
/// <param name="Https">HomePort answers on the https port.</param>
/// <param name="Redirect">HomePort answers on the plain http port beside it.</param>
/// <param name="Problem">Why one of them isn't open, in words.</param>
internal sealed record EdgeStatus(bool Https, bool Redirect, string? Problem)
{
    public static EdgeStatus Closed { get; } = new(false, false, null);
}

/// <summary>
/// Opens and closes HomePort's two outside ports while it runs, as <see cref="HttpsSettings"/> says. They're configuration
/// endpoints of Kestrel's, added only once HomePort has started: endpoints that are there at startup take the place of the
/// http port, and a port that's taken would keep HomePort from starting. A port that can't be opened is logged and tried
/// again, and never touches the http port.
/// <para>
/// Kestrel doesn't say whether a port it was told about later really opened. So HomePort connects to it and looks whether the
/// connection arrives here (<see cref="IsProbe"/>): another program may have the port.
/// </para>
/// </summary>
internal sealed partial class EdgeListeners(
    EdgeEndpoints endpoints, EdgeCertificates certificates, CertificateHousekeeping housekeeping, HostNetworks networks, OpenConnections connections, SeenVisitors visitors, IServiceScopeFactory scopes, IServer server, IHostApplicationLifetime lifetime,
    ILogger<EdgeListeners> logger) : BackgroundService, ITriedSetting
{
    private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(30);

    // After certificates couldn't be read: soon at first, since one that was removed may still be served, then twice as long
    // each time up to the usual look.
    private static readonly TimeSpan ReadAgain = TimeSpan.FromSeconds(2);

    // Closing a port waits up to 5 seconds for its connections before Kestrel opens the next.
    private static readonly TimeSpan OpensWithin = TimeSpan.FromSeconds(10);

    private const string CertificatesUnread = "HomePort couldn't read its certificates, so what changed isn't in use yet. It keeps trying; its log says more.";

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _probes = new();
    private volatile HttpsSettings _settings = new();
    private volatile EdgeStatus _status = EdgeStatus.Closed;
    // Counts the changes to the certificates, and which one was read (0: none yet) and tried last.
    private int _certificates = 1;
    private int _certificatesRead;
    private int _certificatesTried;
    private int _failedReads;
    // What went wrong last, reading the certificates and in the whole round, so it's logged once and not at every try.
    private string? _readFailure;
    private string? _failure;

    public string Section => HttpsSettings.Section;

    /// <summary>The settings in use.</summary>
    public HttpsSettings Settings => _settings;

    public EdgeStatus Status => _status;

    /// <summary>The status changed.</summary>
    public event Action? Changed;

    /// <summary>
    /// Before HomePort answers its first request, so the http port is never open on an address where it shouldn't be. Never
    /// throws: https mustn't keep HomePort from starting.
    /// </summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            Take((await db.Settings.FindAsync([Section], cancellationToken))?.Json);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // AddressChanges reads them again soon.
            LogFailed(logger, exception.GetType().Name);
        }
    }

    public Task ApplyAsync(string? json, CancellationToken cancellationToken)
    {
        Take(json);
        Wake();
        return Task.CompletedTask;
    }

    /// <summary>After a change to the certificates.</summary>
    public void CertificatesChanged()
    {
        Interlocked.Increment(ref _certificates);
        Wake();
    }

    /// <summary>
    /// Whether HomePort's http port is closed on the address a connection came in on. Once an Admin chose an address for https,
    /// that's the only thing there, also while https is off: the http port is for the proxy, on the other network. The network
    /// card's other addresses, such as its IPv6 ones, lead to the same people and are closed too.
    /// </summary>
    public bool IsClosed(EndPoint? local) => IsClosed(_settings, local);

    private bool IsClosed(HttpsSettings settings, EndPoint? local)
    {
        if (settings.Bound is not { } address || address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback) || local is not IPEndPoint at)
        {
            return false;
        }

        var (bound, here) = (HostNetworks.Plain(address), HostNetworks.Plain(at.Address));
        return here.Equals(bound)
            ? settings.State == HttpsState.Off || (at.Port != settings.Port && at.Port != settings.RedirectPort)
            : networks.Facts?.CardOf(bound).Contains(here) == true;
    }

    /// <summary>
    /// Whoever confirms a change has to come in anew: a connection from before it would work either way. With https on, that's
    /// over https with a certificate that works. When it's no longer on, it's any other way: https as the way in shows nothing then.
    /// </summary>
    public string? Problem(HttpContext http, string? before) =>
        !connections.IsNew(http) ? AddressEndpoints.OldConnection
        : _settings.State == HttpsState.On ? (!EdgeRequests.Is(http) ? "not-own-https" : EdgeRequests.HasCertificate(http) ? null : "certificate")
        : HttpsSettings.Parse(before)?.State == HttpsState.On && EdgeRequests.Is(http) ? "own-https"
        : null;

    /// <summary>The ports HomePort listens on besides these, which they can't use.</summary>
    public IReadOnlySet<int> OtherPorts { get; private set; } = new HashSet<int>();

    /// <summary>Whether a connection from <paramref name="peer"/> is HomePort's own look at the port, and notes that it arrived.</summary>
    internal bool IsProbe(IPEndPoint? peer)
    {
        if (peer is null || _probes.IsEmpty || !_probes.TryGetValue(peer.Port, out var arrived) ||
            !(IPAddress.IsLoopback(HostNetworks.Plain(peer.Address)) || HostNetworks.Plain(peer.Address).Equals(_settings.Bound)))
        {
            return false;
        }

        arrived.TrySetResult();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = lifetime.ApplicationStarted.Register(started.SetResult);
            await started.Task.WaitAsync(stoppingToken);
            OtherPorts = (server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [])
                .Select(address => BindingAddress.Parse(address).Port).ToHashSet();
            housekeeping.Ran += CertificatesChanged;
            while (true)
            {
                try
                {
                    await BringInLineAsync(_settings, stoppingToken);
                    _failure = null;
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    LogChanged(ref _failure, exception);
                    Report(_status with { Problem = "Something went wrong while opening the ports. HomePort tries again in a moment; its log says more." });
                }

                var readAgain = _settings.State != HttpsState.Off && _certificatesRead != Volatile.Read(ref _certificates);
                await _wake.WaitAsync(readAgain ? ReadAgainAfter(_failedReads) : LookEvery, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public override void Dispose()
    {
        housekeeping.Ran -= CertificatesChanged;
        _wake.Dispose();
        base.Dispose();
    }

    internal static TimeSpan ReadAgainAfter(int failedReads)
    {
        var wait = ReadAgain * Math.Pow(2, Math.Clamp(failedReads - 1, 0, 10));
        return wait < LookEvery ? wait : LookEvery;
    }

    private void LogChanged(ref string? last, Exception exception)
    {
        var reason = exception.GetType().Name;
        if (last != reason)
        {
            last = reason;
            LogFailed(logger, reason);
        }
    }

    private void Take(string? json)
    {
        if (HttpsSettings.Parse(json) is not { } settings)
        {
            LogUnreadable(logger);
            settings = new HttpsSettings();
        }

        var before = _settings;
        _settings = settings;
        if (settings.State == HttpsState.Off)
        {
            visitors.Clear();
        }

        if (settings.Version() != before.Version())
        {
            connections.Change(local => IsClosed(settings, local));
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Awake already.
        }
        catch (ObjectDisposedException)
        {
            // HomePort is stopping.
        }
    }

    private async Task BringInLineAsync(HttpsSettings settings, CancellationToken cancellationToken)
    {
        // Closing comes first, and doesn't depend on anything.
        var on = settings.State != HttpsState.Off;
        var (https, redirect) = (on ? Url(settings, settings.Port) : null, on ? Url(settings, settings.RedirectPort) : null);
        endpoints.Keep(https, redirect);
        if (!on)
        {
            certificates.Forget();
            (_certificatesRead, _certificatesTried, _failedReads, _readFailure) = (0, 0, 0, null);
            Report(EdgeStatus.Closed);
            return;
        }

        await ReadCertificatesAsync(cancellationToken);
        if (_readFailure is not null && _certificatesRead == 0)
        {
            // None was ever read, so no port opens yet. One that's open stays so.
            Report(new EdgeStatus(endpoints.Has(EdgeEndpoints.Https, https!), endpoints.Has(EdgeEndpoints.Redirect, redirect!), CertificatesUnread));
            return;
        }

        networks.Refresh();
        var (httpsOpen, httpsProblem) = await OpenAsync(EdgeEndpoints.Https, https!, settings, settings.Port, cancellationToken);
        var (redirectOpen, redirectProblem) = await OpenAsync(EdgeEndpoints.Redirect, redirect!, settings, settings.RedirectPort, cancellationToken);
        Report(new EdgeStatus(httpsOpen, redirectOpen, httpsProblem ?? redirectProblem ?? (_readFailure is null ? null : CertificatesUnread)));
    }

    // Up to the latest change before the read, so one in between isn't lost. What can't be read or opened is tried again.
    private async Task ReadCertificatesAsync(CancellationToken cancellationToken)
    {
        var latest = Volatile.Read(ref _certificates);
        if (_certificatesRead == latest)
        {
            return;
        }

        if (_certificatesTried != latest)
        {
            (_certificatesTried, _failedReads) = (latest, 0);
        }

        try
        {
            var complete = await certificates.RefreshAsync(cancellationToken);
            _readFailure = null;
            if (complete)
            {
                (_certificatesRead, _failedReads) = (latest, 0);
                return;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogChanged(ref _readFailure, exception);
        }

        _failedReads++;
    }

    private async Task<(bool Open, string? Problem)> OpenAsync(string name, string url, HttpsSettings settings, int port, CancellationToken cancellationToken)
    {
        if (endpoints.Has(name, url))
        {
            return (true, null);
        }

        if (!endpoints.Attached)
        {
            return (false, "This HomePort can't open ports of its own.");
        }

        if (OtherPorts.Contains(port))
        {
            return (false, $"HomePort already uses port {port} for http. Choose another one.");
        }

        endpoints.Set(name, url);
        var until = Environment.TickCount64 + (long)OpensWithin.TotalMilliseconds;
        do
        {
            if (await ArrivesAsync(settings.Bound, port, cancellationToken))
            {
                LogOpen(logger, port);
                return (true, null);
            }

            await Task.Delay(100, cancellationToken);
            if (_certificatesTried != Volatile.Read(ref _certificates))
            {
                // Not only after the wait for a port.
                await ReadCertificatesAsync(cancellationToken);
            }
        }
        while (Environment.TickCount64 < until);

        // Taken out again, or Kestrel would take it for open and never try it again.
        endpoints.Set(name, null);
        if (!LowPorts.MayOpen(port))
        {
            LogNotAllowed(logger, port);
            return (false, $"HomePort isn't allowed to open port {port}. In a container, the guide's \"Ports 443 and 80 without root\" has the lines for the Compose file (docs/https.md). If they're there already, Docker is probably too old: it needs 24 or newer. A port from 1024 up always works.");
        }

        LogNotOpen(logger, port);
        return (false, settings.Bound is { } bound && networks.Facts is { } facts && !IPAddress.IsLoopback(bound) && !facts.Own.Any(own => own.Address.Equals(HostNetworks.Plain(bound)))
            ? $"This server doesn't have the address {bound} now, so HomePort can't answer there. It keeps trying."
            : $"HomePort couldn't open port {port}: another program may be using it, or HomePort isn't allowed to. It keeps trying.");
    }

    // Whether a connection to the port arrives in this process.
    private async Task<bool> ArrivesAsync(IPAddress? bound, int port, CancellationToken cancellationToken)
    {
        var to = bound ?? IPAddress.Loopback;
        using var socket = new Socket(to.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        var from = 0;
        try
        {
            socket.Bind(new IPEndPoint(to, 0));
            from = ((IPEndPoint)socket.LocalEndPoint!).Port;
            var arrived = _probes[from] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(1));
            await socket.ConnectAsync(new IPEndPoint(to, port), limit.Token);
            await arrived.Task.WaitAsync(limit.Token);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _probes.TryRemove(from, out _);
        }
    }

    private static string Url(HttpsSettings settings, int port)
    {
        var host = settings.Bound is not { } bound ? "*" : bound.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{bound}]" : bound.ToString();
        return string.Create(CultureInfo.InvariantCulture, $"http://{host}:{port}");
    }

    private void Report(EdgeStatus status)
    {
        if (_status != status)
        {
            _status = status;
            Changed?.Invoke();
        }
    }

    [LoggerMessage(EventId = 2621, Level = LogLevel.Information, Message = "HomePort's own https: port {Port} is open")]
    private static partial void LogOpen(ILogger logger, int port);

    [LoggerMessage(EventId = 2622, Level = LogLevel.Warning, Message = "HomePort's own https: port {Port} couldn't be opened. HomePort carries on without it and tries again")]
    private static partial void LogNotOpen(ILogger logger, int port);

    [LoggerMessage(EventId = 2625, Level = LogLevel.Warning, Message = "HomePort's own https: HomePort isn't allowed to open port {Port}, so it carries on without it. docs/https.md \"Ports 443 and 80 without root\" says what to add to the Compose file. If it's there already, Docker is probably too old: it needs 24 or newer")]
    private static partial void LogNotAllowed(ILogger logger, int port);

    [LoggerMessage(EventId = 2623, Level = LogLevel.Warning, Message = "The saved https settings can't be read, so HomePort's own https is off")]
    private static partial void LogUnreadable(ILogger logger);

    [LoggerMessage(EventId = 2624, Level = LogLevel.Warning, Message = "Bringing HomePort's own https in line with its settings failed ({Reason}); trying again")]
    private static partial void LogFailed(ILogger logger, string reason);
}

/// <summary>The outside ports as Kestrel reads them: configuration that changes while HomePort runs.</summary>
internal sealed class EdgeEndpoints : IConfigurationSource
{
    public const string Https = "HomePortHttps";
    public const string Redirect = "HomePortRedirect";

    private readonly Provider _provider = new();

    /// <summary>Kestrel is the server and knows both endpoints. Not so in most tests.</summary>
    public bool Attached { get; set; }

    public IConfigurationProvider Build(IConfigurationBuilder builder) => _provider;

    public bool Has(string name, string url) => _provider.TryGet(Key(name), out var now) && now == url;

    /// <summary>Opens (or with null closes) one endpoint. Kestrel does it a moment later.</summary>
    public void Set(string name, string? url) => _provider.Change(data =>
    {
        if (url is null)
        {
            return data.Remove(Key(name));
        }

        data[Key(name)] = url;
        return true;
    });

    /// <summary>Closes the endpoints that aren't at these addresses.</summary>
    public void Keep(string? https, string? redirect) => _provider.Change(data =>
        (data.TryGetValue(Key(Https), out var a) && a != https && data.Remove(Key(Https))) |
        (data.TryGetValue(Key(Redirect), out var b) && b != redirect && data.Remove(Key(Redirect))));

    private static string Key(string name) => $"Kestrel:Endpoints:{name}:Url";

    private sealed class Provider : ConfigurationProvider
    {
        // Replaced as a whole: requests read configuration meanwhile.
        public void Change(Func<Dictionary<string, string?>, bool> change)
        {
            var data = new Dictionary<string, string?>(Data, StringComparer.OrdinalIgnoreCase);
            if (change(data))
            {
                Data = data;
                OnReload();
            }
        }
    }
}
