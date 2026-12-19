using System.Net;
using HomePort.Data;
using HomePort.Integrations.YouTube;
using HomePort.Tests.Monitors;
using HomePort.Web.SelfService;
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
    public async Task Repeated_searches_come_from_the_cache_and_searches_are_limited_per_person_and_overall()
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

        // Everyone together: once the hour's searches are used up, nobody reaches YouTube, cached answers still come back.
        var limits = _app.Factory.Services.GetRequiredService<RequestLimits>();
        while (limits.TryHit("youtube-all", YouTubeCompat.AllPerHour, TimeSpan.FromHours(1)))
        {
        }

        (await CompatCalls.GetAsync(other, "/api/v2/homepage/youtube/fresh")).AssertError(HttpStatusCode.TooManyRequests, YouTubeCompat.TooMany);
        (await CompatCalls.GetAsync(other, "/api/v2/homepage/youtube/query1")).AssertSuccess(null);
        Assert.Equal(YouTubeCompat.PerPersonPerMinute, _app.Upstream.Requests.Count);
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
}
