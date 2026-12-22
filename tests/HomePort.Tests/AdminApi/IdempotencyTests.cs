using System.Net;
using System.Net.Http.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.AdminApi;

/// <summary><c>Idempotency-Key</c> on an admin API POST: a retry gets the first answer, a different body under the same key doesn't.</summary>
public sealed class IdempotencyTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    internal sealed record Thing(string Name);

    /// <summary>
    /// A host with one idempotent <c>POST /things</c> that saves an audit entry per run, as admin changes do. <c>X-Token</c>
    /// says which token calls; <c>X-Drop</c> makes the connection drop while the answer is sent; <c>X-Fail-After</c> makes
    /// the handler fail after its change is committed.
    /// </summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly TempDirectory _folder = new();
        private WebApplication _app = null!;

        public int Runs { get; private set; }

        public HttpClient Client { get; private set; } = null!;

        public static async Task<Host> StartAsync()
        {
            var host = new Host();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddDbContext<HomePortDb>(options => options.UseSqlite($"Data Source={Path.Combine(host._folder.Path, "test.db")};Pooling=False"));
            builder.Services.AddSingleton(TimeProvider.System);
            host._app = builder.Build();
            await using (var scope = host._app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<HomePortDb>().Database.EnsureCreatedAsync(Cancel);
            }

            host._app.UseRouting();
            host._app.Use((http, next) =>
            {
                var token = http.Request.Headers["X-Token"].ToString();
                http.User = AgentAuth.PrincipalFor(new ApiTokenAuth.Caller(int.Parse(token, System.Globalization.CultureInfo.InvariantCulture), "t", [AgentScopes.ConfigApply]) { OwnerId = 1, OwnerName = "josh" });
                if (http.Request.Headers.ContainsKey("X-Drop"))
                {
                    http.Response.Body = new DroppedStream();
                }

                Idempotency.PrepareRequest(http);
                return next(http);
            });
            host._app.MapPost("/things", async (Thing thing, HomePortDb db, HttpRequest request) =>
            {
                host.Runs++;
                await AdminWrite.RunAsync(db, async () =>
                {
                    db.AuditLog.Add(new AuditEntry { Action = "thing.create", Detail = thing.Name, Time = DateTime.UtcNow });
                    await db.SaveChangesAsync(Cancel);
                    return null;
                }, Cancel);
                if (request.Headers.ContainsKey("X-Fail-After"))
                {
                    throw new InvalidOperationException("Reading the result back failed");
                }

                return TypedResults.Created($"/things/{host.Runs}", new { thing.Name, run = host.Runs });
            }).WithIdempotency();
            await host._app.StartAsync(Cancel);
            host.Client = host._app.GetTestClient();
            return host;
        }

        public async Task<HttpResponseMessage> PostAsync(string token, string key, string name, string? extraHeader = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/things", UriKind.Relative)) { Content = JsonContent.Create(new Thing(name)) };
            request.Headers.Add("X-Token", token);
            request.Headers.Add(Idempotency.Header, key);
            if (extraHeader is not null)
            {
                request.Headers.Add(extraHeader, "1");
            }

            return await Client.SendAsync(request, Cancel);
        }

        public async Task<int> ChangesAsync()
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<HomePortDb>().AuditLog.CountAsync(a => a.Action == "thing.create", Cancel);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
            _folder.Dispose();
        }
    }

    /// <summary>A response body whose connection is gone: every write fails.</summary>
    private sealed class DroppedStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("The connection dropped");

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException("The connection dropped");

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("The connection dropped");
    }

    [Fact]
    public async Task A_retry_replays_the_answer_and_a_different_request_under_the_same_key_is_refused()
    {
        await using var host = await Host.StartAsync();

        using var first = await host.PostAsync("12", "key-1", "plex");
        using var retry = await host.PostAsync("12", "key-1", "plex");
        var firstBody = await first.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(firstBody, await retry.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(first.Headers.Location, retry.Headers.Location);
        Assert.Equal("true", retry.Headers.GetValues(Idempotency.ReplayedHeader).Single());
        Assert.Equal(1, host.Runs);

        using var reused = await host.PostAsync("12", "key-1", "sonarr");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.Equal("idempotency.key-reused", (await AdminApiTests.ProblemAsync(reused)).GetProperty("code").GetString());

        // Keys belong to their caller: another token's same key is a new request.
        using var otherCaller = await host.PostAsync("13", "key-1", "plex");
        Assert.Equal(HttpStatusCode.Created, otherCaller.StatusCode);
        Assert.Equal(2, host.Runs);

        using var bad = await host.PostAsync("12", "has spaces", "plex");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(2, host.Runs);
    }

    [Fact]
    public async Task A_connection_dropped_while_the_answer_is_sent_never_makes_the_retry_run_again()
    {
        await using var host = await Host.StartAsync();

        try
        {
            using var dropped = await host.PostAsync("12", "key-drop", "plex", "X-Drop");
        }
        catch (IOException)
        {
            // The test server may pass the failed write on to the client.
        }

        using var retry = await host.PostAsync("12", "key-drop", "plex");

        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues(Idempotency.ReplayedHeader).Single());
        Assert.Equal((1, 1), (host.Runs, await host.ChangesAsync()));
    }

    [Fact]
    public async Task A_change_that_was_made_is_never_made_again_even_when_its_answer_was_lost()
    {
        await using var host = await Host.StartAsync();

        try
        {
            using var failed = await host.PostAsync("12", "key-lost", "plex", "X-Fail-After");
            Assert.False(failed.IsSuccessStatusCode);
        }
        catch (InvalidOperationException)
        {
            // The test server may pass the handler's failure on to the client.
        }

        using var retry = await host.PostAsync("12", "key-lost", "plex");

        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Equal("idempotency.answer-lost", (await AdminApiTests.ProblemAsync(retry)).GetProperty("code").GetString());
        Assert.Equal((1, 1), (host.Runs, await host.ChangesAsync()));
    }
}
