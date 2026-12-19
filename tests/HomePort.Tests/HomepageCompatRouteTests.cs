using System.Collections.Concurrent;
using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Homepage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace HomePort.Tests;

/// <summary>
/// Organizr's homepage routes for the media servers, PVRs, download clients, request apps, indexers and Donate
/// (docs/spec/api/index.md, "homepage"), each with the item gate in Organizr's envelope for guests, users, admins and the
/// API key, before anything reaches the app. What each route answers once its app is set up is in the widgets' own tests.
/// </summary>
public sealed class HomepageCompatRouteTests : IDisposable
{
    private const string NotApproved = "User not approved to view this homepage item";

    /// <summary>Method, path (as Organizr's clients send it) and the widget whose item gates it.</summary>
    private static readonly (string Method, string Path, string Type)[] Routes =
    [
        ("GET", "emby/streams", "emby"),
        ("GET", "emby/recent", "emby"),
        ("POST", "emby/metadata", "emby"),
        ("GET", "jellyfin/streams", "jellyfin"),
        ("GET", "jellyfin/recent", "jellyfin"),
        ("POST", "jellyfin/metadata", "jellyfin"),
        ("GET", "sonarr/queue", "sonarrqueue"),
        ("GET", "sonarr/calendar", "sonarr"),
        ("GET", "radarr/queue", "radarrqueue"),
        ("GET", "radarr/calendar", "radarr"),
        ("GET", "lidarr/calendar", "lidarr"),
        ("GET", "couchpotato/calendar", "couchpotato"),
        ("GET", "sickrage/calendar", "sickrage"),
        ("GET", "rtorrent/queue", "rtorrent"),
        ("GET", "deluge/queue", "deluge"),
        ("GET", "transmission/queue", "transmission"),
        ("GET", "utorrent/queue", "utorrent"),
        ("GET", "jdownloader/queue", "jdownloader"),
        ("GET", "nzbget/queue", "nzbget"),
        ("GET", "sabnzbd/queue", "sabnzbd"),
        ("GET", "overseerr/requests", "overseerr"),
        ("GET", "overseerr/requests/movie", "overseerr"),
        ("GET", "overseerr/requests/tv/5", "overseerr"),
        ("GET", "overseerr/requests/all/5/10", "overseerr"),
        ("POST", "overseerr/requests/movie/7/available", "overseerr"),
        ("POST", "overseerr/requests/movie/7/unavailable", "overseerr"),
        ("POST", "overseerr/requests/movie/7/pending", "overseerr"),
        ("POST", "overseerr/requests/movie/7/approve", "overseerr"),
        ("PUT", "overseerr/requests/movie/7/deny", "overseerr"),
        ("DELETE", "overseerr/requests/movie/7", "overseerr"),
        ("POST", "overseerr/requests/movie/7", "overseerr"),
        ("POST", "overseerr/requests/tv/7/1,2", "overseerr"),
        ("GET", "ombi/requests", "ombi"),
        ("GET", "ombi/requests/tv/5/0", "ombi"),
        ("POST", "ombi/requests/movie/7/available", "ombi"),
        ("POST", "ombi/requests/movie/7/unavailable", "ombi"),
        ("POST", "ombi/requests/movie/7/approve", "ombi"),
        ("PUT", "ombi/requests/movie/7/deny", "ombi"),
        ("DELETE", "ombi/requests/movie/7", "ombi"),
        ("POST", "ombi/requests/movie/7", "ombi"),
        ("POST", "jackett/download/", "jackett"),
        ("POST", "jackett/download", "jackett"),
        ("POST", "prowlarr/download/", "prowlarr"),
        ("POST", "prowlarr/download", "prowlarr"),
        ("GET", "donate", "donate"),
        ("GET", "donate/", "donate"),
        ("GET", "donate/500", "donate"),
        ("POST", "donate", "donate"),
    ];

    private readonly OutboundCalls _outbound = new();
    private readonly List<HttpClient> _clients = [];
    private readonly HomePortFactory _factory;

    public HomepageCompatRouteTests()
    {
        _factory = new HomePortFactory
        {
            TestServices = services => services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = _outbound)),
        };
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _clients.ForEach(client => client.Dispose());
        _factory.Dispose();
        _outbound.Dispose();
    }

    [Fact]
    public async Task Without_its_item_every_route_answers_409_naming_the_items_switch_to_everyone()
    {
        var callers = await CallersAsync();
        var widgets = _factory.Services.GetRequiredService<HomepageWidgets>();

        var wrong = new List<string>();
        foreach (var (method, path, type) in Routes)
        {
            var expected = $"{widgets.Find(type)!.EnabledKey} module is not enabled";
            foreach (var (name, client, key) in callers)
            {
                Expect(wrong, $"{name} {method} {path}", await CallAsync(client, key, method, path), HttpStatusCode.Conflict, expected);
            }
        }

        Assert.Empty(wrong);
        Assert.Empty(_outbound.Requests);
    }

    [Fact]
    public async Task An_admin_only_item_refuses_guests_and_users_and_lets_admins_and_the_api_key_reach_the_setup_check()
    {
        await EnableAsync(GroupLevels.Admin);
        var callers = await CallersAsync();

        var wrong = new List<string>();
        foreach (var (method, path, _) in Routes)
        {
            foreach (var (name, client, key) in callers)
            {
                var result = await CallAsync(client, key, method, path);
                if (name is "guest" or "user")
                {
                    Expect(wrong, $"{name} {method} {path}", result, HttpStatusCode.Unauthorized, NotApproved);
                }
                else
                {
                    ExpectNotSetUp(wrong, $"{name} {method} {path}", result);
                }
            }
        }

        Assert.Empty(wrong);
        Assert.Empty(_outbound.Requests);
    }

    [Fact]
    public async Task An_item_for_users_lets_them_in_but_sending_a_search_result_on_stays_with_co_admins()
    {
        await EnableAsync(GroupLevels.User);
        var callers = await CallersAsync();

        var wrong = new List<string>();
        foreach (var (method, path, _) in Routes)
        {
            foreach (var (name, client, key) in callers)
            {
                var result = await CallAsync(client, key, method, path);
                if (name == "guest" || (name == "user" && path.Contains("/download", StringComparison.Ordinal)))
                {
                    Expect(wrong, $"{name} {method} {path}", result, HttpStatusCode.Unauthorized, NotApproved);
                }
                else
                {
                    ExpectNotSetUp(wrong, $"{name} {method} {path}", result);
                }
            }
        }

        Assert.Empty(wrong);
        Assert.Empty(_outbound.Requests);
    }

    [Fact]
    public async Task Scrape_is_a_501_stub_for_everyone_and_fetches_nothing()
    {
        await EnableAsync(GroupLevels.Guest);
        var callers = await CallersAsync();

        foreach (var (_, client, key) in callers)
        {
            using var request = Request(key, HttpMethod.Post, "/api/v2/homepage/scrape");
            request.Content = new FormUrlEncodedContent([new("url", "http://169.254.169.254/latest/meta-data/")]);
            (await CompatCalls.SendAsync(client, request)).AssertError(HttpStatusCode.NotImplemented, HomepageCompatEndpoints.ScrapeDisabled);
        }

        Assert.Empty(_outbound.Requests);
    }

    /// <summary>Every widget's item, on for <paramref name="groupId"/>, with the blocks that have their own switch and group on for it too.</summary>
    private async Task EnableAsync(int groupId)
    {
        await _factory.UpdateAsync(async db =>
        {
            foreach (var type in Routes.Select(route => route.Type).Distinct())
            {
                db.HomepageItems.Add(new HomepageItem { Type = type, Enabled = true, RequiredGroupId = groupId });
            }

            await db.SaveChangesAsync(Cancel);
        });

        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var blocks = new Dictionary<string, object> { ["streams"] = true, ["streamsGroupId"] = groupId, ["recent"] = true, ["recentGroupId"] = groupId };
        await store.SaveAsync("homepage.emby", blocks, Cancel);
        await store.SaveAsync("homepage.jellyfin", blocks, Cancel);
        await store.SaveAsync("homepage.overseerr", new Dictionary<string, object> { ["requestGroupId"] = groupId }, Cancel);
        await store.SaveAsync("homepage.ombi", new Dictionary<string, object> { ["requestGroupId"] = groupId }, Cancel);
        await store.SaveAsync("homepage.jackett", new Dictionary<string, object> { ["blackholeDownload"] = true }, Cancel);
        await store.SaveAsync("homepage.prowlarr", new Dictionary<string, object> { ["blackholeDownload"] = true }, Cancel);
    }

    /// <summary>A guest, a user (group 4) and an admin by session, and the API key without one.</summary>
    private async Task<List<(string Name, HttpClient Client, string? Key)>> CallersAsync()
    {
        string apiKey;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            apiKey = await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
        }

        List<(string Name, HttpClient Client, string? Key)> callers =
        [
            ("guest", _factory.AnonymousClient(), null),
            ("user", await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("route-user"), GroupLevels.User)), null),
            ("admin", await _factory.SignedInClientAsync(await _factory.AddUserAsync(CompatCalls.Unique("route-admin"), GroupLevels.Admin)), null),
            ("api key", _factory.AnonymousClient(), apiKey),
        ];
        _clients.AddRange(callers.Select(caller => caller.Client));
        return callers;
    }

    private static Task<CompatResult> CallAsync(HttpClient client, string? key, string method, string path)
    {
        var request = Request(key, new HttpMethod(method), "/api/v2/homepage/" + path);
        if (method != "GET")
        {
            request.Content = System.Net.Http.Json.JsonContent.Create(new { key = "1", link = "x", token = "x" });
        }

        return CompatCalls.SendAsync(client, request);
    }

    private static HttpRequestMessage Request(string? key, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (key is not null)
        {
            request.Headers.Add("Token", key);
        }

        return request;
    }

    private static void Expect(List<string> wrong, string what, CompatResult result, HttpStatusCode status, string message)
    {
        if (result.Status != status || result.Result != "error" || result.Message != message || result.Data.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            wrong.Add($"{what}: {(int)result.Status} {result.Result} '{result.Message}' data {result.Data.ValueKind}, expected {(int)status} '{message}'");
        }
    }

    /// <summary>Past the switches and groups, nothing is set up: Organizr's 422 naming the first missing key.</summary>
    private static void ExpectNotSetUp(List<string> wrong, string what, CompatResult result)
    {
        if (result.Status != HttpStatusCode.UnprocessableEntity || result.Result != "error" ||
            result.Message?.EndsWith(" was not supplied", StringComparison.Ordinal) != true || result.Data.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            wrong.Add($"{what}: {(int)result.Status} {result.Result} '{result.Message}' data {result.Data.ValueKind}, expected 422 '... was not supplied'");
        }
    }

    private sealed class OutboundCalls : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Uri?> _requests = new();

        public IReadOnlyList<Uri?> Requests => [.. _requests];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Enqueue(request.RequestUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
