using System.Net;
using System.Text;
using HomePort.Data;
using HomePort.Integrations;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Monitors;

/// <summary>
/// A stand-in for a monitoring app's HTTP API. <see cref="Respond"/> answers each request (synthetic data only); it
/// records what it was asked, can be down, and can send headers and then stall, as a broken app might.
/// </summary>
internal sealed class FakeUpstream : HttpMessageHandler
{
    /// <summary>Text in the exception thrown when <see cref="Down"/>; it must never reach a log or a response.</summary>
    public const string ErrorDetail = "unreachable https://monitor.test/?token=leaky-detail";

    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    public bool Down { get; set; }

    /// <summary>Answer 200 with headers, then never finish the body.</summary>
    public bool StallBody { get; set; }

    /// <summary>Requests that get no answer at all until whoever sent them gives up.</summary>
    public Func<HttpRequestMessage, bool>? StallWhen { get; set; }

    private int _stalledReadsCancelled;

    /// <summary>Reads of a stalled body (<see cref="StallBody"/>) that the reader gave up on.</summary>
    public int StalledReadsCancelled => Volatile.Read(ref _stalledReadsCancelled);

    public List<HttpRequestMessage> Requests { get; } = [];

    public List<string> Paths
    {
        get
        {
            lock (Requests)
            {
                return [.. Requests.Select(r => r.RequestUri!.PathAndQuery)];
            }
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        if (Down)
        {
            throw new HttpRequestException(ErrorDetail);
        }

        if (StallBody)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(() => Interlocked.Increment(ref _stalledReadsCancelled))) });
        }

        if (StallWhen?.Invoke(request) == true)
        {
            return NeverAsync(cancellationToken);
        }

        return Task.FromResult(Respond(request));
    }

    private static async Task<HttpResponseMessage> NeverAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("Never reached.");
    }

    public static HttpResponseMessage Text(string body, string mediaType = "text/plain") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    public static HttpResponseMessage Json(string body) => Text(body, "application/json");

    public static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("nope") };

    /// <summary>Registers this fake as the HTTP handler of the integration client <paramref name="name"/>, for every TLS mode.</summary>
    public void Register(IServiceCollection services, string name)
    {
        foreach (var tls in Enum.GetValues<IntegrationTls>())
        {
            services.AddHttpClient(IntegrationHttp.ClientName(name, tls)).ConfigurePrimaryHttpMessageHandler(() => this);
        }
    }

    private sealed class StallingStream(Action cancelled) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled();
                throw;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>HomePort with one fake monitoring app behind the integration client <c>name</c>, and helpers the widget tests share.</summary>
internal sealed class MonitorTestApp : IDisposable
{
    public MonitorTestApp(string clientName, TimeSpan? requestTimeout = null)
    {
        RequestTimeout = requestTimeout;
        Factory = new HomePortFactory
        {
            TestServices = services =>
            {
                Upstream.Register(services, clientName);
                if (RequestTimeout is { } timeout)
                {
                    services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = timeout);
                }

                Configure?.Invoke(services);
            },
        };
    }

    /// <summary>The integrations' request timeout. Read when the app is first used, so a test may change it before then.</summary>
    public TimeSpan? RequestTimeout { get; set; }

    /// <summary>More test services, added when the app is first used.</summary>
    public Action<IServiceCollection>? Configure { get; set; }

    public FakeUpstream Upstream { get; } = new();

    public HomePortFactory Factory { get; }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async Task AddItemAsync(string type, bool enabled = true, int groupId = GroupLevels.User) =>
        await Factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = type, Enabled = enabled, Order = 10, RequiredGroupId = groupId });
            await db.SaveChangesAsync(Cancel);
        });

    public async Task SaveAsync<T>(string section, T settings)
        where T : class
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, settings, Cancel);
    }

    public async Task SetSecretAsync(string name, string value)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(name, value, Cancel);
    }

    public async Task<string?> SecretAsync(string name)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(name, Cancel);
    }

    public async Task<T> SettingsAsync<T>(string section)
        where T : class, new()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<T>(section, Cancel);
    }

    public async Task<HttpClient> UserAsync(int groupId = GroupLevels.User) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync(CompatCalls.Unique("mon"), groupId));

    /// <summary>The card's data route, as homepage.js calls it.</summary>
    public static async Task<(HttpStatusCode Status, string Body)> CardAsync(HttpClient client, string type)
    {
        using var response = await client.GetHomepageDataAsync(new Uri("/homepage/data/" + type, UriKind.Relative), Cancel);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Cancel));
    }

    /// <summary>Asserts that none of <paramref name="secrets"/> (nor the fake's error text) is in any log entry.</summary>
    public void AssertNotLogged(params string[] secrets)
    {
        foreach (var secret in secrets.Append("leaky-detail"))
        {
            Assert.DoesNotContain(Factory.Logs.Entries, entry => entry.Message.Contains(secret, StringComparison.Ordinal));
        }
    }

    public void Dispose()
    {
        Factory.Dispose();
        Upstream.Dispose();
    }
}
