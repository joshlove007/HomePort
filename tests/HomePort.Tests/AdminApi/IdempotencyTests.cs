using System.Net;
using System.Net.Http.Json;
using HomePort.Data;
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

    [Fact]
    public async Task A_retry_replays_the_answer_and_a_different_request_under_the_same_key_is_refused()
    {
        using var folder = new TempDirectory();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<HomePortDb>(options => options.UseSqlite($"Data Source={Path.Combine(folder.Path, "test.db")};Pooling=False"));
        builder.Services.AddSingleton(TimeProvider.System);
        await using var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<HomePortDb>().Database.EnsureCreatedAsync(Cancel);
        }

        var runs = 0;
        app.UseRouting();
        app.Use((http, next) =>
        {
            var token = http.Request.Headers["X-Token"].ToString();
            http.User = AgentAuth.PrincipalFor(new ApiTokenAuth.Caller(int.Parse(token, System.Globalization.CultureInfo.InvariantCulture), "t", [AgentScopes.ConfigApply]) { OwnerId = 1, OwnerName = "josh" });
            Idempotency.PrepareRequest(http);
            return next(http);
        });
        app.MapPost("/things", (Thing thing) =>
        {
            runs++;
            return TypedResults.Created($"/things/{runs}", new { thing.Name, run = runs });
        }).WithIdempotency();
        await app.StartAsync(Cancel);
        using var client = app.GetTestClient();

        async Task<HttpResponseMessage> PostAsync(string token, string key, string name)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/things", UriKind.Relative)) { Content = JsonContent.Create(new Thing(name)) };
            request.Headers.Add("X-Token", token);
            request.Headers.Add(Idempotency.Header, key);
            return await client.SendAsync(request, Cancel);
        }

        using var first = await PostAsync("12", "key-1", "plex");
        using var retry = await PostAsync("12", "key-1", "plex");
        var firstBody = await first.Content.ReadAsStringAsync(Cancel);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(firstBody, await retry.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(first.Headers.Location, retry.Headers.Location);
        Assert.Equal("true", retry.Headers.GetValues(Idempotency.ReplayedHeader).Single());
        Assert.Equal(1, runs);

        using var reused = await PostAsync("12", "key-1", "sonarr");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reused.StatusCode);
        Assert.Equal("idempotency.key-reused", (await AdminApiTests.ProblemAsync(reused)).GetProperty("code").GetString());

        // Keys belong to their caller: another token's same key is a new request.
        using var otherCaller = await PostAsync("13", "key-1", "plex");
        Assert.Equal(HttpStatusCode.Created, otherCaller.StatusCode);
        Assert.Equal(2, runs);

        using var bad = await PostAsync("12", "has spaces", "plex");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(2, runs);
    }
}
