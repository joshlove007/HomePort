using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.HomeAssistant;
using HomePort.Integrations.Nextcloud;
using HomePort.Integrations.Rss;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.AppCards;
using HomePort.Web.Homepage.Widgets.HomeAssistant;
using HomePort.Web.Homepage.Widgets.Immich;
using HomePort.Web.Homepage.Widgets.Rss;
using HomePort.Web.Homepage.Widgets.Vaultwarden;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.AppCards;

/// <summary>The simple app cards: Home Assistant, Immich, Nextcloud, RSS and Vaultwarden.</summary>
public sealed class AppCardTests
{
    private const string Token = "synthetic-app-card-token-0123456789";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<(HttpStatusCode Status, JsonElement Data, string Body)> CardAsync(MonitorTestApp app, string type)
    {
        using var client = await app.UserAsync();
        var (status, body) = await MonitorTestApp.CardAsync(client, type);
        return (status, status == HttpStatusCode.OK ? JsonElement.Parse(body) : default, body);
    }

    private static async Task SetUpAsync(MonitorTestApp app, AppCardApp card, Action<AppCardSettings>? change = null)
    {
        var settings = new AppCardSettings { Url = "http://app.lan:8080" };
        change?.Invoke(settings);
        await app.AddItemAsync(card.Type);
        await app.SaveAsync(card.Section, settings);
        if (card.SecretName is { } name)
        {
            await app.SetSecretAsync(name, Token);
        }
    }

    private static Dictionary<string, string> Lines(JsonElement data) =>
        data.GetProperty("lines").EnumerateArray().ToDictionary(line => line.GetProperty("label").GetString()!, line => line.GetProperty("value").GetString()!);

    [Fact]
    public async Task Home_assistant_shows_the_picked_entities_with_the_token_kept_on_the_server()
    {
        using var app = new MonitorTestApp(HomeAssistantWidget.TypeId);
        app.Upstream.Respond = request => request.Headers.Authorization?.ToString() != "Bearer " + Token
            ? FakeUpstream.Status(HttpStatusCode.Unauthorized)
            : request.RequestUri!.AbsolutePath switch
            {
                "/api/config" => FakeUpstream.Json("""{"location_name": "Home", "version": "2026.12.1"}"""),
                "/api/states/sensor.living_room" => FakeUpstream.Json("""{"entity_id": "sensor.living_room", "state": "21.5", "attributes": {"friendly_name": "Living room", "unit_of_measurement": "°C"}}"""),
                "/api/states/lock.front_door" => FakeUpstream.Json("""{"entity_id": "lock.front_door", "state": "locked", "attributes": {}}"""),
                _ => FakeUpstream.Status(HttpStatusCode.NotFound),
            };
        await SetUpAsync(app, HomeAssistantWidget.App, settings => settings.Entities = "sensor.living_room, lock.front_door, light.gone");

        var (status, data, body) = await CardAsync(app, HomeAssistantWidget.TypeId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Home · Home Assistant 2026.12.1", data.GetProperty("note").GetString());
        // One Home Assistant doesn't know is left out.
        Assert.Equal(new Dictionary<string, string> { ["Living room"] = "21.5 °C", ["lock.front_door"] = "locked" }, Lines(data));
        Assert.Equal("http://app.lan:8080/", data.GetProperty("open").GetString());
        Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
        app.AssertNotLogged(Token);
    }

    [Fact]
    public async Task Home_assistant_says_so_when_an_entity_is_refused_or_the_config_isnt_home_assistants()
    {
        using var app = new MonitorTestApp(HomeAssistantWidget.TypeId);
        app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/api/config"
            ? FakeUpstream.Json("""{"location_name": "Home", "version": "2026.12.1"}""")
            : FakeUpstream.Status(HttpStatusCode.Forbidden);
        await SetUpAsync(app, HomeAssistantWidget.App, settings => settings.Entities = "sensor.a");

        var refused = await CardAsync(app, HomeAssistantWidget.TypeId);
        app.Upstream.Respond = _ => FakeUpstream.Json("""{"error": "maintenance"}""");
        await app.SaveAsync(HomeAssistantWidget.App.Section, new AppCardSettings { Url = "http://other.lan" });
        await app.SetSecretAsync(HomeAssistantWidget.App.SecretName!, Token);
        var notHomeAssistant = await CardAsync(app, HomeAssistantWidget.TypeId);

        Assert.Equal(HomepageCardFailure.Credentials, refused.Data.GetProperty("failure").GetString());
        Assert.Equal(HomepageCardFailure.Settings, notHomeAssistant.Data.GetProperty("failure").GetString());
    }

    [Fact]
    public async Task A_refused_key_is_the_homepages_credentials_failure_and_a_down_app_is_cant_reach()
    {
        using var app = new MonitorTestApp(ImmichWidget.TypeId);
        app.Upstream.Respond = _ => FakeUpstream.Status(HttpStatusCode.Unauthorized);
        await SetUpAsync(app, ImmichWidget.App);

        var refused = await CardAsync(app, ImmichWidget.TypeId);
        // A new key, so the cached refusal (for the old one) isn't used.
        await app.SetSecretAsync(ImmichWidget.App.SecretName!, "another-synthetic-key-0123456789");
        app.Upstream.Down = true;
        var down = await CardAsync(app, ImmichWidget.TypeId);

        Assert.Equal(HomepageCardFailure.Credentials, refused.Data.GetProperty("failure").GetString());
        Assert.Equal(HttpStatusCode.BadGateway, down.Status);
        app.AssertNotLogged(Token);
    }

    [Fact]
    public async Task Immich_counts_photos_videos_and_space_and_asks_the_old_path_on_older_servers()
    {
        using var app = new MonitorTestApp(ImmichWidget.TypeId);
        app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/api/server-info/statistics" && request.Headers.GetValues("x-api-key").Single() == Token
            ? FakeUpstream.Json("""{"photos": 12345, "videos": 678, "usage": 53687091200, "usageByUser": []}""")
            : FakeUpstream.Status(HttpStatusCode.NotFound);
        await SetUpAsync(app, ImmichWidget.App);

        var (_, data, _) = await CardAsync(app, ImmichWidget.TypeId);

        Assert.Equal(new Dictionary<string, string> { ["Photos"] = "12,345", ["Videos"] = "678", ["Space used"] = "50 GB" }, Lines(data));
        Assert.Equal(["/api/server/statistics", "/api/server-info/statistics"], app.Upstream.Paths);
    }

    [Fact]
    public void Nextcloud_reads_its_counts_whether_numbers_or_text()
    {
        var info = NextcloudClient.Parse(Encoding.UTF8.GetBytes("""
            {"ocs": {"data": {"nextcloud": {"system": {"version": "30.0.4.1", "freespace": 1099511627776},
             "storage": {"num_users": "12", "num_files": 345678}}, "activeUsers": {"last24hours": 5}}}}
            """));

        Assert.Equal(new NextcloudInfo("30.0.4.1", 1099511627776, 12, 345678, 5), info);
        Assert.Null(NextcloudClient.Parse(Encoding.UTF8.GetBytes("""{"ocs": {"meta": {"status": "failure"}}}""")));
    }

    [Fact]
    public void Rss_reads_rss_and_atom_and_only_keeps_web_links()
    {
        var rss = RssClient.Parse(Encoding.UTF8.GetBytes("""
            <rss version="2.0"><channel><title>Synthetic news</title>
            <item><title>First  post</title><link>https://news.example/1</link><pubDate>Mon, 21 Dec 2026 09:00:00 GMT</pubDate></item>
            <item><title>Sneaky</title><link>javascript:alert(1)</link></item>
            </channel></rss>
            """))!.Value;
        var atom = RssClient.Parse(Encoding.UTF8.GetBytes("""
            <feed xmlns="http://www.w3.org/2005/Atom"><title>Synthetic blog</title>
            <entry><title>Hello</title><link rel="alternate" href="https://blog.example/hello"/><updated>2026-12-20T10:00:00Z</updated></entry>
            </feed>
            """))!.Value;

        Assert.Equal("Synthetic news", rss.Title);
        Assert.Equal(new RssItem("First post", "https://news.example/1", new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero)), rss.Items[0]);
        Assert.Null(rss.Items[1].Link);
        Assert.Equal("Synthetic blog", atom.Title);
        Assert.Equal(new RssItem("Hello", "https://blog.example/hello", new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero)), Assert.Single(atom.Items));
        Assert.Null(RssClient.Parse(Encoding.UTF8.GetBytes("<html><body>Not a feed</body></html>")));

        // A relative link is read against the feed's own address.
        var relative = RssClient.Parse(Encoding.UTF8.GetBytes("""<feed xmlns="http://www.w3.org/2005/Atom"><entry><title>Rel</title><link href="/posts/1"/></entry></feed>"""), new Uri("https://blog.example/feed.xml"))!.Value;
        Assert.Equal("https://blog.example/posts/1", Assert.Single(relative.Items).Link);

        // xml:base, on the feed or nearer, moves where relative links point.
        var based = RssClient.Parse(Encoding.UTF8.GetBytes("""
            <feed xmlns="http://www.w3.org/2005/Atom" xml:base="/blog/">
            <entry><title>One</title><link href="1"/></entry>
            <entry xml:base="https://mirror.example/posts/"><title>Two</title><link href="2"/></entry>
            </feed>
            """), new Uri("https://blog.example/feed.xml"))!.Value;
        Assert.Equal(["https://blog.example/blog/1", "https://mirror.example/posts/2"], based.Items.Select(item => item.Link));
    }

    [Fact]
    public void A_feed_with_a_dtd_is_refused_so_it_can_never_pull_in_other_files()
    {
        var withEntity = Encoding.UTF8.GetBytes("""
            <?xml version="1.0"?><!DOCTYPE rss [<!ENTITY secret SYSTEM "file:///etc/hostname">]>
            <rss version="2.0"><channel><title>&secret;</title></channel></rss>
            """);

        Assert.Null(RssClient.Parse(withEntity));
    }

    [Fact]
    public async Task The_rss_card_reads_the_feed_address_with_its_query_and_shows_the_newest_entries()
    {
        using var app = new MonitorTestApp(RssWidget.TypeId);
        var items = string.Concat(Enumerable.Range(1, 8).Select(n => $"<item><title>Entry {n}</title><link>https://news.example/{n}</link></item>"));
        app.Upstream.Respond = request => request.RequestUri!.PathAndQuery == "/tag:video/feeds/videos.xml?channel_id=abc"
            ? FakeUpstream.Text($"<rss version=\"2.0\"><channel><title>Synthetic channel</title>{items}</channel></rss>", "application/rss+xml")
            : FakeUpstream.Status(HttpStatusCode.NotFound);
        await SetUpAsync(app, RssWidget.App, settings =>
        {
            // A colon in the first segment is part of the path, not a scheme.
            settings.Url = "https://video.example/tag:video/feeds/videos.xml?channel_id=abc";
            settings.Limit = 3;
        });

        var (status, data, _) = await CardAsync(app, RssWidget.TypeId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Synthetic channel", data.GetProperty("note").GetString());
        Assert.Equal(["Entry 1", "Entry 2", "Entry 3"], data.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("label").GetString()));
        Assert.Equal("https://news.example/1", data.GetProperty("lines")[0].GetProperty("link").GetString());
        // The feed itself is XML: "Open" only goes where an admin points it.
        Assert.Equal(JsonValueKind.Null, data.GetProperty("open").ValueKind);
        // Entries lead to other people's sites, so they don't get HomePort's address.
        await app.Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            await db.SaveChangesAsync(Cancel);
        });
        using var client = await app.UserAsync();
        var page = await client.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        Assert.Contains("class=\"hp-appcard-label\" target=\"_blank\" rel=\"noopener noreferrer\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Vaultwarden_is_only_asked_whether_it_is_alive()
    {
        using var app = new MonitorTestApp(VaultwardenWidget.TypeId);
        app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/alive" ? FakeUpstream.Json("\"2026-12-22T10:00:00Z\"") : FakeUpstream.Status(HttpStatusCode.NotFound);
        await SetUpAsync(app, VaultwardenWidget.App, settings => settings.LinkUrl = "https://vault.example/#/vault");

        var (status, data, _) = await CardAsync(app, VaultwardenWidget.TypeId);
        // Another address (so the shared reading is fresh) behind a proxy that says the vault is down.
        app.Upstream.Respond = _ => FakeUpstream.Status(HttpStatusCode.BadGateway);
        await app.SaveAsync(VaultwardenWidget.App.Section, new AppCardSettings { Url = "http://vault.lan" });
        var behindProxy = await CardAsync(app, VaultwardenWidget.TypeId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(data.GetProperty("empty").GetBoolean());
        // A browser link keeps its fragment.
        Assert.Equal("https://vault.example/#/vault", data.GetProperty("open").GetString());
        Assert.All(app.Upstream.Requests, request => Assert.Null(request.Headers.Authorization));
        // Down for now is the homepage's temporary "can't reach", not a settings problem.
        Assert.Equal(HttpStatusCode.BadGateway, behindProxy.Status);

        // So is a rate limit: the homepage keeps retrying, and the card comes back once the app does.
        app.Upstream.Respond = _ => FakeUpstream.Status(HttpStatusCode.TooManyRequests);
        await app.SaveAsync(VaultwardenWidget.App.Section, new AppCardSettings { Url = "http://busy-vault.lan" });
        Assert.Equal(HttpStatusCode.BadGateway, (await CardAsync(app, VaultwardenWidget.TypeId)).Status);
    }

    [Fact]
    public async Task Open_never_hands_the_browser_a_url_with_a_user_name_or_password()
    {
        using var app = new MonitorTestApp(VaultwardenWidget.TypeId);
        app.Upstream.Respond = _ => FakeUpstream.Json("\"2026-12-22T10:00:00Z\"");
        await SetUpAsync(app, VaultwardenWidget.App, settings => settings.Url = "http://someone:synthetic-password@vault.lan");

        var (status, data, body) = await CardAsync(app, VaultwardenWidget.TypeId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("open").ValueKind);
        Assert.DoesNotContain("synthetic-password", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_rss_card_keeps_repeated_slashes_in_the_feed_path()
    {
        using var app = new MonitorTestApp(RssWidget.TypeId);
        app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "//feeds/news.xml"
            ? FakeUpstream.Text("<rss version=\"2.0\"><channel><title>Doubled</title><item><title>One</title></item></channel></rss>", "application/rss+xml")
            : FakeUpstream.Status(HttpStatusCode.NotFound);
        await SetUpAsync(app, RssWidget.App, settings => settings.Url = "https://news.example//feeds/news.xml");

        var (status, data, _) = await CardAsync(app, RssWidget.TypeId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Doubled", data.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Co_admins_change_the_card_but_not_where_the_token_goes_or_what_it_reads()
    {
        using var app = new MonitorTestApp(HomeAssistantWidget.TypeId);
        await SetUpAsync(app, HomeAssistantWidget.App, settings => settings.Entities = "sensor.a");
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var form = new AppCardSettings { Url = "https://attacker.example", Entities = "lock.front_door", LinkUrl = "https://phish.example", Header = "House" };

        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            Assert.Null(await AppCardAdmin.SaveAsync(scope.ServiceProvider, HomeAssistantWidget.App, coAdmin, form, "stolen", Cancel));
        }

        var saved = await app.SettingsAsync<AppCardSettings>(HomeAssistantWidget.App.Section);
        Assert.Equal(("http://app.lan:8080", "sensor.a", string.Empty, "House"), (saved.Url, saved.Entities, saved.LinkUrl, saved.Header));
        Assert.Equal(Token, await app.SecretAsync(HomeAssistantWidget.App.SecretName!));

        // An admin moving the URL must type the token again, and entity ids are checked.
        await using (var scope = app.Factory.Services.CreateAsyncScope())
        {
            var moved = await AppCardAdmin.SaveAsync(scope.ServiceProvider, HomeAssistantWidget.App, admin, form, SecretStore.Masked, Cancel);
            Assert.Equal(AppCardAdmin.ReenterSecret(HomeAssistantWidget.App), moved?.Message);
            var badEntity = new AppCardSettings { Url = "http://app.lan:8080", Entities = "sensor.a; DROP" };
            Assert.NotNull(await AppCardAdmin.SaveAsync(scope.ServiceProvider, HomeAssistantWidget.App, admin, badEntity, SecretStore.Masked, Cancel));
        }

        Assert.Equal("http://app.lan:8080", (await app.SettingsAsync<AppCardSettings>(HomeAssistantWidget.App.Section)).Url);
    }

    [Fact]
    public void Home_assistant_entity_ids_are_checked_before_they_go_into_a_path()
    {
        Assert.True(HomeAssistantClient.IsEntityId("sensor.living_room_temperature"));
        Assert.False(HomeAssistantClient.IsEntityId("sensor/../../api/services"));
        Assert.False(HomeAssistantClient.IsEntityId("Sensor.Upper"));
    }
}
