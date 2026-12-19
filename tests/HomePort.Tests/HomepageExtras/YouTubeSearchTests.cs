using System.Net;
using HomePort.Data;
using HomePort.Integrations.YouTube;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using Microsoft.Extensions.DependencyInjection;
using HomePort.Web.Homepage.Widgets.Misc;

namespace HomePort.Tests.HomepageExtras;

public sealed class YouTubeSearchTests : IDisposable
{
    private const string ApiKey = "synthetic-youtube-key";
    private const string Path = "/api/v2/homepage/youtube/Some%20Movie%20trailer";

    private const string Results = """
        {"kind": "youtube#searchListResponse", "items": [
          {"kind": "youtube#searchResult", "id": {"kind": "youtube#video", "videoId": "abc123"},
           "snippet": {"title": "Some Movie - Trailer", "channelTitle": "Studio", "publishedAt": "2026-01-01T00:00:00Z", "description": "long text",
                       "thumbnails": {"default": {"url": "https://i.ytimg.com/vi/abc123/default.jpg"}, "high": {"url": "http://insecure.example.test/x.jpg"}}}},
          {"kind": "youtube#searchResult", "id": {"kind": "youtube#channel", "channelId": "c1"}, "snippet": {"title": "A channel"}}
        ]}
        """;

    private readonly MonitorTestApp _app = new(YouTubeCompat.ClientName, TimeSpan.FromMinutes(2));

    public YouTubeSearchTests() =>
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/youtube/v3/search" && request.RequestUri.Query.Contains("key=" + ApiKey, StringComparison.Ordinal)
            ? FakeUpstream.Json(Results)
            : FakeUpstream.Status(HttpStatusCode.BadRequest);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Signed_in_people_search_with_the_stored_key_and_get_youtubes_shape_without_it()
    {
        using var guest = _app.Factory.AnonymousClient();
        using var user = await _app.UserAsync();
        (await CompatCalls.GetAsync(guest, Path)).AssertError(HttpStatusCode.Unauthorized, "Not Authorized");
        (await CompatCalls.GetAsync(user, Path)).AssertError(HttpStatusCode.UnprocessableEntity, YouTubeCompat.MissingKey);
        await _app.SetSecretAsync(YouTubeClient.ApiKeySecret, ApiKey);

        var result = await CompatCalls.GetAsync(user, Path);

        result.AssertSuccess(null);
        var item = Assert.Single(result.Data.GetProperty("items").EnumerateArray());
        Assert.Equal("abc123", item.GetProperty("id").GetProperty("videoId").GetString());
        Assert.Equal("Some Movie - Trailer", item.GetProperty("snippet").GetProperty("title").GetString());
        Assert.Equal("https://i.ytimg.com/vi/abc123/default.jpg", item.GetProperty("snippet").GetProperty("thumbnails").GetProperty("default").GetProperty("url").GetString());
        Assert.False(item.GetProperty("snippet").GetProperty("thumbnails").TryGetProperty("high", out _));
        Assert.DoesNotContain(ApiKey, result.Data.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("q=Some%20Movie%20trailer", Assert.Single(_app.Upstream.Requests).RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Repeated_searches_come_from_the_cache_and_searches_are_limited_per_minute_and_per_day()
    {
        await _app.SetSecretAsync(YouTubeClient.ApiKeySecret, ApiKey);
        using var user = await _app.UserAsync();
        using var other = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, Path)).AssertSuccess(null);
        (await CompatCalls.GetAsync(other, "/api/v2/homepage/youtube/some%20%20MOVIE%20trailer%20")).AssertSuccess(null);
        Assert.Single(_app.Upstream.Requests);

        for (var i = 1; i < YouTubeCompat.PerPersonPerMinute; i++)
        {
            (await CompatCalls.GetAsync(user, $"/api/v2/homepage/youtube/query{i}")).AssertSuccess(null);
        }

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/youtube/one-too-many")).AssertError(HttpStatusCode.TooManyRequests, YouTubeCompat.TooMany);
        (await CompatCalls.GetAsync(user, Path)).AssertSuccess(null);
        Assert.Equal(YouTubeCompat.PerPersonPerMinute, _app.Upstream.Requests.Count);

        // Everyone together: the admin's daily number, here 7, counts every search that reached YouTube. Cached ones still come back.
        await _app.SaveAsync(YouTubeSettings.Section, new YouTubeSettings { DailySearches = 7 });
        (await CompatCalls.GetAsync(other, "/api/v2/homepage/youtube/fresh1")).AssertSuccess(null);
        (await CompatCalls.GetAsync(other, "/api/v2/homepage/youtube/fresh2")).AssertSuccess(null);
        (await CompatCalls.GetAsync(other, "/api/v2/homepage/youtube/fresh3")).AssertError(HttpStatusCode.TooManyRequests, YouTubeCompat.TooMany);
        (await CompatCalls.GetAsync(other, "/api/v2/homepage/youtube/query1")).AssertSuccess(null);
        Assert.Equal(7, _app.Upstream.Requests.Count);
    }

    [Fact]
    public async Task Simultaneous_identical_searches_join_one_call_and_spend_one_slot()
    {
        using var release = new ManualResetEventSlim();
        _app.Upstream.Respond = request =>
        {
            release.Wait(TimeSpan.FromSeconds(30));
            return FakeUpstream.Json(Results);
        };
        await _app.SetSecretAsync(YouTubeClient.ApiKeySecret, ApiKey);
        await _app.SaveAsync(YouTubeSettings.Section, new YouTubeSettings { DailySearches = 1 });
        var clients = new List<HttpClient>();
        for (var i = 0; i < 6; i++)
        {
            clients.Add(await _app.UserAsync());
        }

        // All at once: only the one that would make the call asks the quota; the rest join it, whoever comes first.
        var searches = clients.Take(5).Select((client, i) => CompatCalls.GetAsync(client, i % 2 == 0 ? Path : "/api/v2/homepage/youtube/SOME%20movie%20%20trailer")).ToList();
        while (_app.Upstream.Requests.Count == 0)
        {
            await Task.Delay(10, Cancel);
        }

        await Task.Delay(300, Cancel);
        release.Set();

        foreach (var result in await Task.WhenAll(searches))
        {
            result.AssertSuccess(null);
        }

        Assert.Single(_app.Upstream.Requests);
        // That was the day's one slot: a different search is refused without calling YouTube.
        (await CompatCalls.GetAsync(clients[5], "/api/v2/homepage/youtube/another")).AssertError(HttpStatusCode.TooManyRequests, YouTubeCompat.TooMany);
        Assert.Single(_app.Upstream.Requests);
        clients.ForEach(client => client.Dispose());
    }
    [Fact]
    public void The_daily_quota_counts_per_person_and_overall_over_a_sliding_day()
    {
        var clock = new Clock();
        var quota = new YouTubeQuota(clock);

        Assert.All(Enumerable.Range(0, YouTubeCompat.PerPersonPerDay), _ => Assert.True(quota.TryHit("1", YouTubeCompat.PerPersonPerDay, 90)));
        Assert.False(quota.TryHit("1", YouTubeCompat.PerPersonPerDay, 90));
        Assert.True(quota.TryHit("2", YouTubeCompat.PerPersonPerDay, 21));
        Assert.False(quota.TryHit("3", YouTubeCompat.PerPersonPerDay, 21));
        Assert.False(quota.TryHit("3", YouTubeCompat.PerPersonPerDay, 0));

        clock.Now += YouTubeQuota.Day;
        Assert.True(quota.TryHit("1", YouTubeCompat.PerPersonPerDay, 21));
    }

    [Fact]
    public async Task Only_admins_set_the_key_and_the_daily_number()
    {
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Assert.Equal(YouTubeSettings.DefaultDailySearches, (await store.GetAsync<YouTubeSettings>(YouTubeSettings.Section, Cancel)).DailySearches);
        Assert.NotNull(await MiscAdmin.SaveAsync(db, store, secrets, TimeProvider.System, coAdmin, ApiKey, 500, Cancel));
        Assert.NotNull(await MiscAdmin.SaveAsync(db, store, secrets, TimeProvider.System, admin, null, -1, Cancel));
        Assert.Null(await MiscAdmin.SaveAsync(db, store, secrets, TimeProvider.System, admin, ApiKey, 50, Cancel));

        Assert.Equal(50, (await store.GetAsync<YouTubeSettings>(YouTubeSettings.Section, Cancel)).DailySearches);
        Assert.Equal(ApiKey, await secrets.GetAsync(YouTubeClient.ApiKeySecret, Cancel));
        Assert.Equal("YouTube: daily searches, API key", Assert.Single(await _app.Factory.AuditAsync("homepage.update")).Detail);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }
    [Fact]
    public async Task A_refused_key_cross_site_requests_and_an_unreachable_youtube_say_so_without_the_key()
    {
        await _app.SetSecretAsync(YouTubeClient.ApiKeySecret, "wrong-synthetic-key");
        using var user = await _app.UserAsync(GroupLevels.User);
        using var crossSite = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/homepage/youtube/trailer", UriKind.Relative));
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");

        (await CompatCalls.GetAsync(user, Path)).AssertError(HttpStatusCode.Conflict, YouTubeCompat.ConnectionError);
        (await CompatCalls.SendAsync(user, crossSite)).AssertError(HttpStatusCode.Unauthorized, "Not authorized for current Route: /api/v2/homepage/youtube/trailer");
        _app.Upstream.Down = true;
        (await CompatCalls.GetAsync(user, Path)).AssertError(HttpStatusCode.InternalServerError, YouTubeCompat.ConnectionError);
        _app.AssertNotLogged("wrong-synthetic-key");
    }

    [Fact]
    public async Task A_refused_search_is_gone_before_anyone_hears_so_a_retry_starts_its_own()
    {
        var cache = new YouTubeSearchCache(TimeProvider.System);
        using var admitting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var winner = Task.Run(() => cache.Search("Some Movie", () =>
        {
            admitting.Set();
            release.Wait(Cancel);
            return false;
        }, () => throw new InvalidOperationException("never called"), out _), Cancel);

        Assert.True(admitting.Wait(TimeSpan.FromSeconds(10), Cancel));
        var joiner = cache.Search("some  movie", () => true, () => throw new InvalidOperationException("never called"), out var joined);
        Assert.True(joined);

        release.Set();
        Assert.True((await joiner).Limited);
        Assert.True((await winner).Limited);

        var admitted = false;
        var retry = cache.Search("Some Movie", () => admitted = true,
            () => Task.FromResult(new YouTubeAnswer(HttpStatusCode.OK, [])), out var retryJoined);
        Assert.False(retryJoined);
        Assert.False((await retry).Limited);
        Assert.True(admitted);
    }
}
