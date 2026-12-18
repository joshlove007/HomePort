using System.Net;
using HomePort.Data;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class HomepageImageTests : IDisposable
{
    private readonly HomePortFactory _factory = new() { TestServices = services => services.AddSingleton(TestArtWidget.Catalog()) };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private async Task SetUpAsync(bool enabled = true, int groupId = GroupLevels.User)
    {
        await _factory.UpdateAsync(async db =>
        {
            db.HomepageItems.RemoveRange(db.HomepageItems);
            db.HomepageItems.Add(new HomepageItem { Type = "test-art", Enabled = enabled, RequiredGroupId = groupId });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.test-art", new TestArtWidget.Settings { Url = "http://art.test" }, Cancel);
        });
    }

    private static Uri ImageUri(string img, int width = 20, string key = "k") =>
        new($"/api/v2/homepage/image?source=test-art&img={img}&height=10&width={width}&key={Uri.EscapeDataString(key)}", UriKind.Relative);

    [Fact]
    public async Task The_image_proxy_requires_the_sources_gate()
    {
        await SetUpAsync(groupId: GroupLevels.PowerUser);
        using var guest = _factory.AnonymousClient();
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync("img-user", GroupLevels.User));

        (await CompatCalls.GetAsync(guest, ImageUri("gate-guest").OriginalString)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(user, ImageUri("gate-user").OriginalString)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        Assert.False(TestArtWidget.Calls.ContainsKey("gate-guest"));

        await SetUpAsync(enabled: false, groupId: GroupLevels.Guest);
        (await CompatCalls.GetAsync(guest, ImageUri("gate-off").OriginalString)).AssertError(HttpStatusCode.Conflict, "homepageTestArtEnabled module is not enabled");
    }

    [Fact]
    public async Task Images_are_cached_privately_until_they_expire_or_a_refresh_is_asked_for()
    {
        await SetUpAsync();
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("img-cache", GroupLevels.User));
        var expected = (byte[])[.. TestArtWidget.Jpeg, 100];

        var first = await GetImageAsync(client, ImageUri("cache-me"));
        // Another key, and a width that snaps to the same size step (100), is the same cached image.
        var second = await GetImageAsync(client, ImageUri("cache-me", width: 90, key: "other-key"));

        Assert.Equal(expected, first);
        Assert.Equal(expected, second);
        Assert.Equal(1, TestArtWidget.Calls["cache-me"]);

        var file = Assert.Single(Directory.GetFiles(HomepageImages.CacheFolder(Options()), "test-art-*.jpg"));
        Assert.DoesNotContain("cache-me", file, StringComparison.Ordinal);

        await GetImageAsync(client, ImageUri("cache-me", key: "k$123"));
        Assert.Equal(2, TestArtWidget.Calls["cache-me"]);

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - HomepageImages.CacheLifetime - TimeSpan.FromHours(1));
        await GetImageAsync(client, ImageUri("cache-me"));
        Assert.Equal(3, TestArtWidget.Calls["cache-me"]);

        // Another size step is another image.
        Assert.Equal((byte[])[.. TestArtWidget.Jpeg, unchecked((byte)300)], await GetImageAsync(client, ImageUri("cache-me", width: 250)));

        // The cache folder is never served as files.
        using var direct = await client.GetAsync(new Uri($"/cache/images/{Path.GetFileName(file)}", UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, direct.StatusCode);
    }

    [Fact]
    public async Task The_image_proxy_keeps_its_own_cache_header_under_the_compat_no_store_default()
    {
        await SetUpAsync(groupId: GroupLevels.Guest);
        using var guest = _factory.AnonymousClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, ImageUri("own-header"));
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await guest.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true, NoStore: false }, response.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("source=nope&img=a&height=10&width=10")]
    [InlineData("source=test-art&img=a&height=10")]
    [InlineData("source=test-art&img=a&height=0&width=10")]
    [InlineData("source=test-art&height=10&width=10")]
    [InlineData("source=test-art&img=html-page&height=10&width=10")]
    [InlineData("source=test-art&img=down-upstream&height=10&width=10")]
    public async Task Anything_that_is_not_an_image_gets_the_placeholder(string query)
    {
        await SetUpAsync(groupId: GroupLevels.Guest);
        using var guest = _factory.AnonymousClient();

        using var response = await guest.GetAsync(new Uri($"/api/v2/homepage/image?{query}", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HomepageImages.Placeholder, await response.Content.ReadAsByteArrayAsync(Cancel));
        Assert.False(Directory.Exists(HomepageImages.CacheFolder(Options())) && Directory.GetFiles(HomepageImages.CacheFolder(Options())).Length > 0);
    }

    [Fact]
    public async Task Only_known_image_types_are_accepted()
    {
        await SetUpAsync(groupId: GroupLevels.Guest);
        using var guest = _factory.AnonymousClient();

        (await CompatCalls.GetAsync(guest, "/api/v2/homepage/image?source=test-art&img=typed&height=10&width=10&type=Evil"))
            .AssertError(HttpStatusCode.UnprocessableEntity, "type is invalid");
        Assert.False(TestArtWidget.Calls.ContainsKey("typed"));

        Assert.Equal((byte[])[.. TestArtWidget.Jpeg, 100], await GetImageAsync(guest, new Uri("/api/v2/homepage/image?source=test-art&img=typed&height=10&width=10&type=backdrop", UriKind.Relative)));
        Assert.Equal("Backdrop", HomepageImages.KnownImageType("backdrop"));
        Assert.Null(HomepageImages.KnownImageType("../Primary"));
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task Another_sites_pages_only_get_cached_images(string fetchSite)
    {
        await SetUpAsync(groupId: GroupLevels.Guest);
        using var guest = _factory.AnonymousClient();
        var img = $"from-{fetchSite}";

        Assert.Equal(HomepageImages.Placeholder, await GetFromAnotherSiteAsync(guest, ImageUri(img), fetchSite));
        Assert.False(TestArtWidget.Calls.ContainsKey(img));

        var cached = await GetImageAsync(guest, ImageUri(img));
        Assert.Equal(1, TestArtWidget.Calls[img]);

        Assert.Equal(cached, await GetFromAnotherSiteAsync(guest, ImageUri(img, key: "k$force"), fetchSite));
        Assert.Equal(1, TestArtWidget.Calls[img]);

        // The page's own requests still refresh.
        await GetImageAsync(guest, ImageUri(img, key: "k$force"));
        Assert.Equal(2, TestArtWidget.Calls[img]);
    }

    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData(null, "Origin", "https://elsewhere.example", false)]
    [InlineData(null, "Referer", "https://elsewhere.example/page", false)]
    [InlineData(null, "Referer", "http://localhost.evil.example/", false)]
    [InlineData(null, "Origin", "null", false)]
    [InlineData(null, "Referer", "http://localhost/", true)]
    [InlineData(null, "Origin", "http://localhost", true)]
    [InlineData(null, "Referer", "https://portal.example.com/tab/Home", true)]
    [InlineData(null, "Referer", "https://portal.example.com:8443/", false)]
    [InlineData("none", null, null, true)]
    [InlineData("same-origin", null, null, true)]
    [InlineData("cross-site", "Referer", "http://localhost/", false)]
    [InlineData("something-new", null, null, false)]
    public async Task Only_first_party_requests_make_the_proxy_call_the_app(string? fetchSite, string? header, string? value, bool callsApp)
    {
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://portal.example.com")],
            TestServices = services => services.AddSingleton(TestArtWidget.Catalog()),
        };
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "test-art", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.test-art", new TestArtWidget.Settings { Url = "http://art.test" }, Cancel);
        });
        using var guest = factory.AnonymousClient();
        var img = $"first-party-{Guid.NewGuid():N}";
        using var request = new HttpRequestMessage(HttpMethod.Get, ImageUri(img));
        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        if (header is not null)
        {
            request.Headers.TryAddWithoutValidation(header, value);
        }

        using var response = await guest.SendAsync(request, Cancel);
        var bytes = await response.Content.ReadAsByteArrayAsync(Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(callsApp, TestArtWidget.Calls.ContainsKey(img));
        Assert.Equal(callsApp, !bytes.SequenceEqual(HomepageImages.Placeholder));
    }

    [Fact]
    public async Task Clients_without_browser_headers_still_get_cached_images()
    {
        await SetUpAsync(groupId: GroupLevels.Guest);
        using var guest = _factory.AnonymousClient();
        var cached = await GetImageAsync(guest, ImageUri("script-reader"));

        using var response = await guest.GetAsync(ImageUri("script-reader", key: "k$force"), Cancel);

        Assert.Equal(cached, await response.Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal(1, TestArtWidget.Calls["script-reader"]);
    }

    [Fact]
    public async Task On_plain_http_a_sibling_subdomain_only_gets_images_shown_first_party()
    {
        // Over plain HTTP browsers send no Sec-Fetch-Site, so only the Referer tells HomePort's page from a sibling's.
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "http://portal.example.com")],
            TestServices = services => services.AddSingleton(TestArtWidget.Catalog()),
        };
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "test-art", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.test-art", new TestArtWidget.Settings { Url = "http://art.test" }, Cancel);
        });
        using var guest = factory.AnonymousClient();
        var shown = $"shown-{Guid.NewGuid():N}";
        var unseen = $"unseen-{Guid.NewGuid():N}";
        async Task<byte[]> FromAsync(string page, string img, string key = "k")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ImageUri(img, key: key));
            request.Headers.Referrer = new Uri(page);
            using var response = await guest.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsByteArrayAsync(Cancel);
        }

        var firstParty = await FromAsync("http://portal.example.com/", shown);
        var sibling = await FromAsync("http://apps.example.com/page", shown);
        var siblingRefresh = await FromAsync("http://apps.example.com/page", shown, key: "k$force");
        var siblingUnseen = await FromAsync("http://apps.example.com/page", unseen);

        Assert.False(firstParty.SequenceEqual(HomepageImages.Placeholder));
        Assert.Equal(firstParty, sibling);
        Assert.Equal(firstParty, siblingRefresh);
        Assert.Equal(1, TestArtWidget.Calls[shown]);
        Assert.Equal(HomepageImages.Placeholder, siblingUnseen);
        Assert.False(TestArtWidget.Calls.ContainsKey(unseen));
    }

    private static async Task<byte[]> GetFromAnotherSiteAsync(HttpClient client, Uri uri, string fetchSite)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("Sec-Fetch-Site", fetchSite);
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(Cancel);
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(100, 100)]
    [InlineData(101, 150)]
    [InlineData(675, 800)]
    [InlineData(1350, 1600)]
    [InlineData(2400, 2400)]
    [InlineData(4000, 2400)]
    public void Sizes_snap_to_a_few_fixed_steps(int requested, int snapped) => Assert.Equal(snapped, HomepageImages.Snap(requested));

    [Fact]
    public void The_cache_drops_the_least_recently_used_images_beyond_its_cap()
    {
        using var temp = new TempDirectory();
        var folder = new DirectoryInfo(temp.Path);
        var now = DateTime.UtcNow;
        string Write(string name, int bytes, TimeSpan age, TimeSpan? readAgo = null)
        {
            var path = Path.Combine(temp.Path, name);
            File.WriteAllBytes(path, new byte[bytes]);
            File.SetLastWriteTimeUtc(path, now - age);
            File.SetLastAccessTimeUtc(path, now - (readAgo ?? age));
            return path;
        }

        Write("old-but-read.jpg", 400, TimeSpan.FromDays(3), readAgo: TimeSpan.FromMinutes(1));
        Write("oldest.jpg", 400, TimeSpan.FromDays(2));
        Write("older.jpg", 400, TimeSpan.FromDays(1));
        var newest = Write("newest.jpg", 400, TimeSpan.FromDays(4));
        // A write in progress is never evicted (nor counted); one abandoned long ago is cleaned up.
        Write("in-progress.jpg.abc.tmp", 5000, TimeSpan.FromSeconds(10));
        Write("abandoned.jpg.def.tmp", 10, HomepageImages.AbandonedAfter + TimeSpan.FromMinutes(1));

        HomepageImages.EnforceCap(folder, 1000, now, keep: newest);

        Assert.Equal(["in-progress.jpg.abc.tmp", "newest.jpg", "old-but-read.jpg"], folder.EnumerateFiles().Select(f => f.Name).Order());
    }

    [Fact]
    public async Task A_cancelled_cache_write_leaves_no_temporary_file()
    {
        using var temp = new TempDirectory();
        string? started = null;

        // The request is cancelled halfway through writing the temporary file.
        async Task WriteHalfThenCancel(string file, byte[] bytes, CancellationToken cancellationToken)
        {
            started = file;
            await File.WriteAllBytesAsync(file, bytes[..(bytes.Length / 2)], cancellationToken);
            throw new OperationCanceledException();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HomepageImages.WriteCacheAsync(Path.Combine(temp.Path, "art.jpg"), TestArtWidget.Jpeg, DateTime.UtcNow, 1024 * 1024, Cancel, WriteHalfThenCancel));

        Assert.EndsWith(".tmp", started, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task An_image_bigger_than_the_whole_cache_is_served_but_not_stored()
    {
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:ImageCacheMaxMegabytes", "1")],
            TestServices = services => services.AddSingleton(TestArtWidget.Catalog()),
        };
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "test-art", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
            await new SettingsStore(db, TimeProvider.System).SaveAsync("homepage.test-art", new TestArtWidget.Settings { Url = "http://art.test" }, Cancel);
        });
        using var guest = factory.AnonymousClient();

        var bytes = await GetImageAsync(guest, new Uri("/api/v2/homepage/image?source=test-art&img=big-poster&height=10&width=10", UriKind.Relative));

        Assert.Equal(TestArtWidget.BigImageBytes, bytes.Length);
        var folder = HomepageImages.CacheFolder(factory.Services.GetRequiredService<HomePortOptions>());
        Assert.True(!Directory.Exists(folder) || Directory.GetFiles(folder).Length == 0);
    }

    [Fact]
    public async Task A_refusal_is_final_and_cached_copies_are_rechecked_by_widgets_that_ask()
    {
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton(TestGuardedArtWidget.Catalog()) };
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "test-guarded", Enabled = true, RequiredGroupId = GroupLevels.Guest });
            await db.SaveChangesAsync();
        });
        using var guest = factory.AnonymousClient();
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        var prefix = Guid.NewGuid().ToString("N");
        string fresh = $"{prefix}-fresh", aged = $"{prefix}-aged", agedDown = $"{prefix}-down";
        Uri Image(string img) => new($"/api/v2/homepage/image?source=test-guarded&img={img}&height=100&width=100", UriKind.Relative);
        string File(string img) => HomepageImages.CachePath(options, "test-guarded", new HomepageImageRequest(img, 100, 100, null));
        foreach (var img in new[] { fresh, aged, agedDown })
        {
            Assert.Equal(TestArtWidget.Jpeg, await GetImageAsync(guest, Image(img)));
        }

        System.IO.File.SetLastWriteTimeUtc(File(aged), DateTime.UtcNow - HomepageImages.CacheLifetime - TimeSpan.FromHours(1));
        System.IO.File.SetLastWriteTimeUtc(File(agedDown), DateTime.UtcNow - HomepageImages.CacheLifetime - TimeSpan.FromHours(1));
        TestGuardedArtWidget.Refused[fresh] = true;
        TestGuardedArtWidget.Refused[aged] = true;
        TestGuardedArtWidget.Refused[agedDown] = true;
        TestGuardedArtWidget.Down[agedDown] = true;

        // Cross-site requests only get cached copies, and never from a widget that re-checks them.
        using (var crossSite = new HttpRequestMessage(HttpMethod.Get, Image(fresh)))
        {
            crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
            using var response = await guest.SendAsync(crossSite, Cancel);
            Assert.Equal(HomepageImages.Placeholder, await response.Content.ReadAsByteArrayAsync(Cancel));
        }

        Assert.Equal(HomepageImages.Placeholder, await GetImageBytesAsync(guest, Image(fresh)));
        Assert.Equal(HomepageImages.Placeholder, await GetImageBytesAsync(guest, Image(aged)));
        Assert.Equal(HomepageImages.Placeholder, await GetImageBytesAsync(guest, Image(agedDown)));
        Assert.False(System.IO.File.Exists(File(fresh)));
        Assert.False(System.IO.File.Exists(File(aged)));
        Assert.False(System.IO.File.Exists(File(agedDown)));
        Assert.True(new TestArtWidget().ChecksCachedImages is false && new TestGuardedArtWidget().ChecksCachedImages);
    }

    [Fact]
    public void Only_real_image_formats_are_recognised()
    {
        Assert.Equal("image/jpeg", HomepageImages.ContentTypeOf(TestArtWidget.Jpeg));
        Assert.Equal("image/png", HomepageImages.ContentTypeOf([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0]));
        Assert.Equal("image/gif", HomepageImages.ContentTypeOf("GIF89a..."u8));
        Assert.Equal("image/webp", HomepageImages.ContentTypeOf("RIFF\0\0\0\0WEBPVP8 "u8));
        Assert.Null(HomepageImages.ContentTypeOf("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8));
        Assert.Null(HomepageImages.ContentTypeOf([]));
    }

    private HomePortOptions Options() => _factory.Services.GetRequiredService<HomePortOptions>();

    /// <summary>The bytes HomePort's own page would get for <paramref name="uri"/>, whatever they are.</summary>
    private static async Task<byte[]> GetImageBytesAsync(HttpClient client, Uri uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.SendAsync(request, Cancel);
        return await response.Content.ReadAsByteArrayAsync(Cancel);
    }

    /// <summary>Asks for an image as HomePort's own page would (a browser that sends <c>Sec-Fetch-Site</c>).</summary>
    private static async Task<byte[]> GetImageAsync(HttpClient client, Uri uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true, MaxAge: null });
        return await response.Content.ReadAsByteArrayAsync(Cancel);
    }
}
