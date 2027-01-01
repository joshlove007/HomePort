using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using HomePort.Data;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HomePort.Tests.Gate;

/// <summary>How long HomePort takes to stop with things still open, over real connections, and that it stops cleanly (docs/gate.md "Updates and restarts").</summary>
public sealed class QuickStopTests
{
    private const string App = "app.example.com";

    // .NET's own wait is 30 seconds. Leaves room for a busy machine.
    private static readonly TimeSpan Limit = QuickStop.Requests + QuickStop.Handlers + TimeSpan.FromSeconds(8);

    private static readonly TimeSpan Guard = TimeSpan.FromMinutes(2);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sockets_and_event_streams_end_at_once()
    {
        await using var home = await Home.StartAsync();
        using var socket = await home.ConnectAsync("answers");
        using var silent = await home.ConnectAsync("silent");
        var stream = home.DrainAsync("/events?id=events");
        await home.Backend.Call("events").ToSend.Writer.WriteAsync("one", Cancel);
        // Its headers are on their way to the browser, so the gate can tell what it is.
        await home.StreamStarted.Task.WaitAsync(Guard, Cancel);

        var stopping = home.StopAsync();

        var goodbye = await socket.ReceiveAsync(new byte[100], Cancel).AsTask(Guard);
        Assert.Equal((WebSocketMessageType.Close, WebSocketCloseStatus.EndpointUnavailable, "HomePort is restarting"),
            (goodbye.MessageType, socket.CloseStatus, socket.CloseStatusDescription));
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", Cancel);
        var took = await stopping;
        Assert.True(took < QuickStop.Requests, $"It took {took}.");
        Assert.Equal((WebSocketCloseStatus.NormalClosure, "bye"), await home.Backend.Call("answers").Closed.Task.WaitAsync(Guard, Cancel));
        await home.Backend.Call("events").Gone.Task.WaitAsync(Guard, Cancel);
        Assert.NotNull(await stream.WaitAsync(Guard, Cancel));
        Assert.True(home.Background.Finished);
    }

    [Fact]
    public async Task A_request_gets_a_few_seconds_and_no_more()
    {
        await using var home = await Home.StartAsync();
        var quick = home.DrainAsync("/poll?id=quick");
        var never = home.DrainAsync("/poll?id=never");
        await home.Backend.Call("quick").Arrived.Task.WaitAsync(Guard, Cancel);
        await home.Backend.Call("never").Arrived.Task.WaitAsync(Guard, Cancel);

        var stopping = home.StopAsync();
        await Task.Delay(TimeSpan.FromSeconds(1), Cancel);
        await home.Backend.Call("quick").ToSend.Writer.WriteAsync("answer", Cancel);

        Assert.Null(await quick.WaitAsync(Guard, Cancel));
        var took = await stopping;
        Assert.InRange(took, QuickStop.Requests - TimeSpan.FromMilliseconds(500), Limit);
        Assert.NotNull(await never.WaitAsync(Guard, Cancel));
        await home.Backend.Call("never").Gone.Task.WaitAsync(Guard, Cancel);
        Assert.True(home.Background.Finished);
    }

    [Theory]
    [InlineData(SaveKind.Slow, true)]
    [InlineData(SaveKind.TooSlow, false)]
    [InlineData(SaveKind.Deaf, false)]
    public async Task A_save_in_progress_is_there_with_its_audit_entry_or_not_at_all(SaveKind kind, bool saved)
    {
        await using var home = await Home.StartAsync();
        home.Commits.Kind = kind;
        var request = home.DrainAsync("/test/save");
        await home.Commits.Reached.Task.WaitAsync(Guard, Cancel);

        var took = await home.StopAsync();

        Assert.True(took < Limit, $"It took {took}.");
        Assert.Equal(saved, await request.WaitAsync(Guard, Cancel) is null);
        // Even when a request uses up all of its time.
        Assert.True(home.Background.Finished);
        await using var db = new HomePortDb(new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={home.Factory.DatabasePath};Pooling=False").Options);
        Assert.Equal((saved, saved), (await db.Announcements.AnyAsync(Cancel), await db.AuditLog.AnyAsync(a => a.Action == "test.save", Cancel)));
    }

    public enum SaveKind
    {
        /// <summary>Done within the time a request gets.</summary>
        Slow,

        /// <summary>Goes on until its request is cut off.</summary>
        TooSlow,

        /// <summary>Doesn't notice that either.</summary>
        Deaf,
    }

    /// <summary>Holds up a save right before its commit, when both rows are written.</summary>
    private sealed class SlowCommits : DbTransactionInterceptor
    {
        public SaveKind? Kind { get; set; }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Over { get; } = new();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Kind is { } kind && eventData.Context!.ChangeTracker.Entries<Announcement>().Any())
            {
                Reached.TrySetResult();
                await (kind switch
                {
                    SaveKind.Slow => Task.Delay(TimeSpan.FromSeconds(2), cancellationToken),
                    SaveKind.TooSlow => Task.Delay(Timeout.Infinite, cancellationToken),
                    _ => Task.Delay(Timeout.Infinite, Over.Token),
                });
            }

            return result;
        }
    }

    /// <summary>Puts something away when HomePort stops, as the access log and the session times do.</summary>
    private sealed class PutsAway : IHostedService
    {
        public bool Finished { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            Finished = true;
        }
    }

    private sealed class SaveEndpoint : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path != "/test/save")
                {
                    await nextMiddleware(context);
                    return;
                }

                var db = context.RequestServices.GetRequiredService<HomePortDb>();
                db.Announcements.Add(new Announcement { Title = "Hello" });
                db.AuditLog.Add(new AuditEntry { Action = "test.save", Time = DateTime.UtcNow });
                await db.SaveChangesAsync(context.RequestAborted);
            });
            next(app);
        };
    }

    /// <summary>A HomePort of its own on a real port, in front of an app everybody may open.</summary>
    private sealed class Home : IAsyncDisposable
    {
        private readonly HttpClient _client = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
        private Uri _address = null!;

        public required StreamingBackend Backend { get; init; }

        public required HomePortFactory Factory { get; init; }

        public SlowCommits Commits { get; private init; } = null!;

        public PutsAway Background { get; private init; } = null!;

        public TaskCompletionSource StreamStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Home> StartAsync()
        {
            var (commits, background) = (new SlowCommits(), new PutsAway());
            var home = new Home
            {
                Backend = await StreamingBackend.StartAsync(),
                Commits = commits,
                Background = background,
                Factory = new HomePortFactory
                {
                    Settings = [("HomePort:PublicUrl", "https://portal.example.com")],
                    TestServices = services =>
                    {
                        services.AddSingleton<IHostedService>(background);
                        services.AddTransient<IStartupFilter, SaveEndpoint>();
                        services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(commits));
                    },
                },
            };
            home.Factory.UseKestrel(0);
            home.Factory.StartServer();
            home._address = new Uri(home.Factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
            await home.Factory.UpdateAsync(async db =>
            {
                await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true });
                db.GatedApps.Add(new GatedApp { Host = App, BackendUrl = home.Backend.Url, AllowLocalBackend = true, Mode = GateMode.Open });
                await db.SaveChangesAsync();
            });
            await home.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync();
            return home;
        }

        /// <summary>As <c>docker stop</c> does it; how long it took until the last service was done.</summary>
        public async Task<TimeSpan> StopAsync()
        {
            var lifetime = Factory.Services.GetRequiredService<IHostApplicationLifetime>();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lifetime.ApplicationStopped.Register(stopped.SetResult);
            var clock = Stopwatch.StartNew();
            lifetime.StopApplication();
            await stopped.Task.WaitAsync(Guard, Cancel);
            return clock.Elapsed;
        }

        public async Task<ClientWebSocket> ConnectAsync(string id)
        {
            var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("Host", App);
            socket.Options.Proxy = null;
            await socket.ConnectAsync(new UriBuilder(_address) { Scheme = "ws", Path = "/ws", Query = $"id={id}" }.Uri, Cancel);
            return socket;
        }

        /// <summary>Asks the app and reads to the end: null when all of the answer came, otherwise what broke it off.</summary>
        public async Task<Exception?> DrainAsync(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_address, path));
            request.Headers.Host = App;
            try
            {
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                StreamStarted.TrySetResult();
                await response.Content.CopyToAsync(Stream.Null, Cancel);
                return null;
            }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                return e;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Commits.Over.CancelAsync();
            _client.Dispose();
            await Factory.DisposeAsync();
            await Backend.DisposeAsync();
            Commits.Over.Dispose();
        }
    }
}
