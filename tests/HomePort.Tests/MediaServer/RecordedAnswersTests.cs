using System.Net;
using System.Text;
using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.MediaServer;

namespace HomePort.Tests.MediaServer;

/// <summary>
/// Answers recorded from throwaway Emby 4.10.3 and Jellyfin 10.8.13 servers (December 2026), trimmed and with their
/// server ids and names replaced, where they differ from what the fakes assumed.
/// </summary>
public sealed class RecordedAnswersTests
{
    private const string EmbyUserId = "f978036671da46ffb3d89b640b617347";

    // GET /Users/<id>/Items/Latest?IncludeItemTypes=MusicAlbum on Emby 4.10.3: the newest items of every type.
    private const string EmbyLatestAskedForAlbums = """
        [{"Name":"Test Show","ServerId":"e0000000000000000000000000000001","Id":"18","DateCreated":"2026-12-22T12:12:43.5298916Z","IsFolder":true,"Type":"Series","UserData":{"UnplayedItemCount":2,"PlaybackPositionTicks":0,"PlayCount":0,"IsFavorite":false,"Played":false},"AirDays":[],"ImageTags":{},"BackdropImageTags":[]},
         {"Name":"Kids Pattern","ServerId":"e0000000000000000000000000000001","Id":"12","DateCreated":"2026-12-22T12:12:43.0000000Z","RunTimeTicks":50230000,"IsFolder":false,"Type":"Movie","UserData":{"PlaybackPositionTicks":0,"PlayCount":0,"IsFavorite":false,"Played":false},"ImageTags":{"Primary":"p"},"BackdropImageTags":[],"MediaType":"Video"},
         {"Name":"Test Album","ServerId":"e0000000000000000000000000000001","Id":"17","DateCreated":"2026-12-22T12:12:43.0000000Z","RunTimeTicks":50416330,"IsFolder":true,"Type":"MusicAlbum","UserData":{"PlaybackPositionTicks":0,"PlayCount":0,"IsFavorite":false,"Played":false},"Artists":["Test Artist"],"ArtistItems":[{"Name":"Test Artist","Id":"16"}],"Composers":[],"AlbumArtist":"Test Artist","AlbumArtists":[{"Name":"Test Artist","Id":"16"}],"ImageTags":{"Primary":"p"},"BackdropImageTags":[]}]
        """;

    // GET /Users/<id>/Items?ParentId=7&Recursive=true&Ids=17&...&IncludeItemTypes=MusicAlbum on Emby 4.10.3. Without the
    // type it answers {"Items":[],"TotalRecordCount":0}, and /Items/17/Ancestors answers [].
    private const string EmbyAlbumInLibrary = """
        {"Items":[{"Name":"Test Album","ServerId":"e0000000000000000000000000000001","Id":"17","RunTimeTicks":50416330,"IsFolder":true,"Type":"MusicAlbum","Artists":["Test Artist"],"ArtistItems":[{"Name":"Test Artist","Id":"16"}],"Composers":[],"AlbumArtist":"Test Artist","AlbumArtists":[{"Name":"Test Artist","Id":"16"}]}],"TotalRecordCount":0}
        """;

    // GET /System/Info/Public on Jellyfin 10.8.13 and on a current one.
    private const string Jellyfin108PublicInfo = """
        {"LocalAddress":"http://172.17.0.3:8096","ServerName":"media","Version":"10.8.13","ProductName":"Jellyfin Server","OperatingSystem":"Linux","Id":"j0000000000000000000000000000001","StartupWizardCompleted":true}
        """;

    private const string JellyfinCurrentPublicInfo = """
        {"LocalAddress":"http://172.17.0.4:8096","ServerName":"media","Version":"12.4.0","ProductName":"Jellyfin Server","OperatingSystem":"","Id":"j0000000000000000000000000000002","StartupWizardCompleted":true}
        """;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("MusicAlbum", "17")]
    [InlineData("Movie", "12")]
    [InlineData("Episode", "18")]
    public async Task Emby_s_latest_items_keep_only_the_type_asked_for(string itemType, string expected)
    {
        using var server = new Recorded((_, _) => Answer(HttpStatusCode.OK, EmbyLatestAskedForAlbums, "application/json"));
        var client = new MediaServerClient(server.Client("http://emby.test:8096/"));

        var items = await client.GetLatestAsync(new MediaServerAuth(MediaServerKind.Emby, "key"), EmbyUserId, itemType, 10, Cancel);

        Assert.Equal(expected, Assert.Single(items).Id);
        var asked = Assert.Single(server.Requests);
        Assert.Contains($"IncludeItemTypes={(itemType == "MusicAlbum" ? "Audio" : itemType)}&", asked, StringComparison.Ordinal);
        Assert.Contains("Fields=DateCreated,Overview,ProductionYear", asked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_emby_album_is_found_in_its_library_when_asked_for_by_type()
    {
        using var server = new Recorded((path, _) => path.Contains("IncludeItemTypes=MusicAlbum", StringComparison.Ordinal)
            ? Answer(HttpStatusCode.OK, EmbyAlbumInLibrary, "application/json")
            : Answer(HttpStatusCode.OK, """{"Items":[],"TotalRecordCount":0}""", "application/json"));
        var client = new MediaServerClient(server.Client("http://emby.test:8096/"));
        var auth = new MediaServerAuth(MediaServerKind.Emby, "key");

        Assert.Empty((await client.GetItemsInLibraryAsync(auth, EmbyUserId, "7", ["17"], null, Cancel))!);
        Assert.Equal(["17"], (await client.GetItemsInLibraryAsync(auth, EmbyUserId, "7", ["17"], "MusicAlbum", Cancel))!);
        Assert.EndsWith("&IncludeItemTypes=MusicAlbum", server.Requests.Last(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Jellyfin108PublicInfo, "Jellyfin 10.8.13 can't approve Quick Connect for another account (that came in Jellyfin 10.9)")]
    [InlineData(JellyfinCurrentPublicInfo, "Jellyfin answered 400 to POST /QuickConnect/Authorize")]
    public async Task A_refused_quick_connect_approval_says_when_jellyfin_is_too_old_for_it(string publicInfo, string message)
    {
        // Jellyfin 10.8.13 answers a pending code approved with the API key for another account like this.
        using var server = new Recorded((path, method) => method == HttpMethod.Post
            ? Answer(HttpStatusCode.BadRequest, "Error processing request.", "text/plain")
            : Answer(HttpStatusCode.OK, publicInfo, "application/json"));
        var client = new JellyfinClient(server.Client("http://jellyfin.test:8096/"));

        var refused = await Assert.ThrowsAsync<IntegrationException>(() =>
            client.AuthorizeQuickConnectAsync(new JellyfinCaller(new Uri("http://jellyfin.test:8096"), "HomePort", "key"), "123456", "e65274fb4f3749cd8fdfeecac006e213", Cancel));

        Assert.StartsWith(message, refused.Message, StringComparison.Ordinal);
        Assert.Equal(["/QuickConnect/Authorize", "/System/Info/Public"], server.Requests.Select(request => request.Split('?')[0]));
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body, string mediaType) =>
        new(status) { Content = new StringContent(body.Trim(), Encoding.UTF8, mediaType) };

    /// <summary>Answers every request with <paramref name="answer"/> (given the path and query, and the method) and records the paths.</summary>
    private sealed class Recorded(Func<string, HttpMethod, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public HttpClient Client(string baseUrl) => new(this, disposeHandler: false) { BaseAddress = new Uri(baseUrl) };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Requests.Add(path);
            return Task.FromResult(answer(path, request.Method));
        }
    }
}
