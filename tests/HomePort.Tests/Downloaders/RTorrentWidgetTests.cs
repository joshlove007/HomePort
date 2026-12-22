using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.RTorrent;
using HomePort.Web.Homepage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HomePort.Tests.Downloaders;

public sealed class RTorrentWidgetTests : IDisposable
{
    private const string QueuePath = "/api/v2/homepage/rtorrent/queue";

    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static CancellationToken Cancel => DownloaderTestApp.Cancel;

    private static RTorrentSettings Settings(Action<RTorrentSettings>? change = null)
    {
        var settings = new RTorrentSettings { Url = FakeRTorrent.BaseUrl, Username = FakeRTorrent.Username };
        change?.Invoke(settings);
        return settings;
    }

    private Task SetUpAsync(RTorrentSettings? settings = null, string? password = FakeRTorrent.Password) =>
        _app.SetUpAsync("rtorrent", settings ?? Settings(), RTorrentSettings.PasswordSecret, password);

    [Fact]
    public async Task The_card_and_compat_route_list_torrents_sorted_filtered_and_limited_without_secrets()
    {
        await SetUpAsync(Settings(s => { s.IgnoreLabel = "Private Stuff"; s.Limit = 3; }));
        using var user = await _app.UserAsync();

        var (status, body) = await DownloaderTestApp.DataAsync(user, "rtorrent");
        var compat = await CompatCalls.GetAsync(user, QueuePath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal(("rTorrent", "1.0 MiB/s", "20 KiB/s"), (data.GetProperty("title").GetString(), data.GetProperty("download").GetString(), data.GetProperty("upload").GetString()));
        // Oldest first by default; the "private stuff" label (URL-encoded by ruTorrent) is left out, then three are listed.
        Assert.Equal("4 torrents · 1 downloading · 1 seeding", data.GetProperty("summary").GetString());
        var items = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Gentoo & <Arch>", "Ubuntu desktop", "Fedora workstation"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(["Checking", "Seeding", "Completed"], items.Select(i => i.GetProperty("state").GetString()));
        Assert.Equal(("1.50", "linux"), (items[1].GetProperty("ratio").GetString(), items[1].GetProperty("category").GetString()));
        compat.AssertSuccess(null);
        var content = compat.Data.GetProperty("content");
        Assert.False(content.GetProperty("historyItems").GetBoolean());
        var torrents = content.GetProperty("queueItems").EnumerateArray().ToList();
        Assert.Equal(["EEE555", "BBB222", "CCC333"], torrents.Select(t => t.GetProperty("hash").GetString()));
        Assert.Equal(1500, torrents[1].GetProperty("ratio").GetInt64());
        // Organizr's row: on/off state, size in bytes, download and upload rates (bytes/s) as leech and seed, the date.
        var ubuntu = torrents[1];
        Assert.Equal(("on", 1_610_612_736L, 0L, 20_480L, 1_700_000_100L, "Seeding"),
            (ubuntu.GetProperty("state").GetString(), ubuntu.GetProperty("size").GetInt64(), ubuntu.GetProperty("leech").GetInt64(),
             ubuntu.GetProperty("seed").GetInt64(), ubuntu.GetProperty("date").GetInt64(), ubuntu.GetProperty("status").GetString()));
        // A stopped, complete torrent is Finished on this route, as Organizr calls it, and Completed on the card.
        Assert.Equal(("off", "Finished"), (torrents[2].GetProperty("state").GetString(), torrents[2].GetProperty("status").GetString()));
        Assert.Equal(["d.multicall2", "d.multicall2"], _app.RTorrent.Methods);
        foreach (var text in new[] { body, compat.Data.GetRawText() })
        {
            Assert.DoesNotContain(FakeRTorrent.Password, text, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-passkey", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/downloads", text, StringComparison.Ordinal);
        }

        _app.AssertNotLogged(FakeRTorrent.Password);
    }

    [Fact]
    public async Task Sorting_reverses_and_the_hide_switches_apply()
    {
        await SetUpAsync(Settings(s => { s.SortOrder = "named"; s.ReverseSorting = true; s.HideSeeding = true; s.HideCompleted = true; }));
        using var user = await _app.UserAsync();

        var items = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "rtorrent")).Body).GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(["Alpine minirootfs", "Debian netinst", "Gentoo & <Arch>"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(("Stopped", "private stuff"), (items[0].GetProperty("state").GetString(), items[0].GetProperty("category").GetString()));
        var debian = items[1];
        Assert.Equal(("Downloading", 45.6), (debian.GetProperty("state").GetString(), debian.GetProperty("percent").GetDouble()));
        Assert.Equal(JsonValueKind.String, debian.GetProperty("eta").ValueKind);
    }

    [Theory]
    [InlineData("labeld", false, new[] { "private stuff", "linux", "linux", "", "" })]
    [InlineData("hasha", false, new[] { "AAA111", "BBB222", "CCC333", "DDD444", "EEE555" })]
    [InlineData("hasha", true, new[] { "EEE555", "DDD444", "CCC333", "BBB222", "AAA111" })]
    public async Task Label_and_hash_orders_sort_by_the_decoded_label_and_the_hash(string order, bool reverse, string[] expected)
    {
        await SetUpAsync(Settings(s => { s.SortOrder = order; s.ReverseSorting = reverse; }));
        using var user = await _app.UserAsync();

        var torrents = (await CompatCalls.GetAsync(user, QueuePath)).Data.GetProperty("content").GetProperty("queueItems").EnumerateArray();

        Assert.Equal(expected, torrents.Select(t => t.GetProperty(order.StartsWith("label", StringComparison.Ordinal) ? "label" : "hash").GetString()));
    }

    [Fact]
    public async Task An_imported_sort_order_sorts_as_the_settings_page_shows_it()
    {
        // The page doesn't offer "addedd", so it shows (and the card sorts by) the default, oldest first.
        await SetUpAsync(Settings(s => s.SortOrder = "addedd"));
        using var user = await _app.UserAsync();

        var torrents = (await CompatCalls.GetAsync(user, QueuePath)).Data.GetProperty("content").GetProperty("queueItems").EnumerateArray();

        Assert.Equal(["EEE555", "BBB222", "CCC333", "AAA111", "DDD444"], torrents.Select(t => t.GetProperty("hash").GetString()));
        Assert.Equal(RTorrentSettings.DefaultSortOrder, RTorrentSettings.SortKey("addedd"));
    }

    [Fact]
    public async Task Several_labels_can_be_hidden_and_a_limit_of_0_lists_up_to_1000()
    {
        await SetUpAsync(Settings(s => { s.IgnoreLabel = "Linux, private%20stuff"; s.Limit = 0; }));
        using var user = await _app.UserAsync();

        var torrents = (await CompatCalls.GetAsync(user, QueuePath)).Data.GetProperty("content").GetProperty("queueItems").EnumerateArray();

        Assert.Equal(["EEE555", "CCC333"], torrents.Select(t => t.GetProperty("hash").GetString()));
        Assert.Equal(RTorrentSettings.UnsetLimit, Settings(s => s.Limit = 0).ListLimit());
    }

    [Theory]
    [InlineData("/RPC2/")]
    [InlineData("/rutorrent/plugins/httprpc/action.php?mode=xmlrpc")]
    public async Task The_override_is_used_exactly_as_typed(string path)
    {
        _app.RTorrent.RpcPath = path;
        await SetUpAsync(Settings(s => s.UrlOverride = FakeRTorrent.BaseUrl + path));
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertSuccess(null);

        Assert.Equal([$"POST {path} d.multicall2"], _app.RTorrent.Requests);
    }

    [Fact]
    public async Task Refused_credentials_are_a_credentials_failure_and_not_retried_at_once()
    {
        await SetUpAsync(password: "wrong-synthetic");
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.Conflict, "rTorrent response error - Check credentials");
        var card = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "rtorrent")).Body);

        Assert.Equal(HomepageCardFailure.Credentials, card.GetProperty("failure").GetString());
        Assert.Equal("rTorrent didn't accept the username and password.", card.GetProperty("problem").GetString());
        Assert.Single(_app.RTorrent.Requests);
    }

    [Fact]
    public async Task An_rtorrent_without_multicall2_is_asked_with_multicall()
    {
        await SetUpAsync();
        _app.RTorrent.Legacy = true;
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, QueuePath)).AssertSuccess(null);

        Assert.Equal(["d.multicall2", "d.multicall"], _app.RTorrent.Methods);
    }

    [Fact]
    public async Task The_override_is_the_xml_rpc_address_and_the_url_isnt_called()
    {
        _app.RTorrent.RpcPath = "/rutorrent/plugins/httprpc/action.php";
        await SetUpAsync(Settings(s => { s.Url = "http://elsewhere.test"; s.UrlOverride = FakeRTorrent.BaseUrl + "/rutorrent/plugins/httprpc/action.php"; }));
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        (await CompatCalls.PostAsync(coAdmin, "/api/v2/test/rtorrent", new { })).AssertSuccess("API Connection succeeded");

        Assert.Equal(["POST /rutorrent/plugins/httprpc/action.php d.multicall2"], _app.RTorrent.Requests);
    }

    public static TheoryData<string> HostileAnswers => new()
    {
        // Entity expansion ("billion laughs") and an external entity: no DTD is read at all.
        """<?xml version="1.0"?><!DOCTYPE r [<!ENTITY a "aaaaaaaaaa"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;"><!ENTITY c "&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;">]><methodResponse><params><param><value><array><data><value><array><data><value><string>&c;</string></value></data></array></value></data></array></value></param></params></methodResponse>""",
        """<?xml version="1.0"?><!DOCTYPE r [<!ENTITY x SYSTEM "file:///etc/passwd">]><methodResponse><params><param><value><string>&x;</string></value></param></params></methodResponse>""",
        // Nested far deeper than an answer ever is.
        "<?xml version=\"1.0\"?><methodResponse><params><param><value>" + string.Concat(Enumerable.Repeat("<array><data><value>", 200)) + "<string>x</string>" +
            string.Concat(Enumerable.Repeat("</value></data></array>", 200)) + "</value></param></params></methodResponse>",
        FakeRTorrent.Fault(-501, "Unsupported target type found."),
        "<methodResponse><params><param><value><struct></struct></value></param></params></methodResponse>",
        "<html><body>Not rTorrent</body></html>",
        // Cut off after the value, or carrying something after it.
        "<methodResponse><params><param><value><array><data></data></array></value></param>",
        "<methodResponse><params><param><value><array><data></data></array></value></param><param><value><string>x</string></value></param></params></methodResponse>",
        "<methodResponse><fault><value><struct><member><name>faultCode</name><value><i4>-506</i4></value></member></struct></value>",
        "<methodResponse><params><param><value><array><data><value><i8>not a number</i8></value></data></array></value></param></params></methodResponse>",
        // Elements inside a scalar (which would also dodge the nesting limit), and a nil that isn't empty.
        "<methodResponse><params><param><value><base64><array><data><value><string>x</string></value></data></array></base64></value></param></params></methodResponse>",
        "<methodResponse><params><param><value><string><b/></string></value></param></params></methodResponse>",
        "<methodResponse><params><param><value><nil>x</nil></value></param></params></methodResponse>",
    };

    [Theory]
    [MemberData(nameof(HostileAnswers))]
    public async Task Malformed_or_hostile_xml_is_an_unreadable_answer(string answer)
    {
        await SetUpAsync();
        _app.RTorrent.RawAnswer = answer;
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "rtorrent")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "rTorrent response error - Check URL and credentials");
    }

    [Fact]
    public async Task An_answer_over_the_size_limit_isnt_read()
    {
        await SetUpAsync();
        _app.RTorrent.RawAnswer = "<methodResponse><params><param><value><string>" + new string('x', RTorrentClient.MaxResponseBytes) + "</string></value></param></params></methodResponse>";
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "rtorrent")).Status);
    }

    [Fact]
    public async Task Unreachable_rtorrent_gives_502_and_500_without_leaking()
    {
        await SetUpAsync();
        _app.RTorrent.Down = true;
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "rtorrent")).Status);
        (await CompatCalls.GetAsync(user, QueuePath)).AssertError(HttpStatusCode.InternalServerError, "rTorrent connection error - Check URL");
        _app.AssertNotLogged("leaky-detail");
    }

    [Fact]
    public void The_reader_takes_escaped_text_and_refuses_documents_over_its_limit()
    {
        var answer = XmlRpc.Read(Encoding.UTF8.GetBytes(
            "<methodResponse><params><param><value><array><data><value>Tom &amp; Jerry</value><value><i4>-3</i4></value><value><boolean>1</boolean></value>" +
            "<value><double>1.5</double></value><value/><value><nil/></value><value><nil></nil></value><value><base64>eA==</base64></value></data></array></value></param></params></methodResponse>"), 10_000);

        Assert.Equal(["Tom & Jerry", -3L, true, 1.5, string.Empty, null, null, null], (List<object?>)answer.Value!);
        Assert.Throws<FormatException>(() => XmlRpc.Read(Encoding.UTF8.GetBytes(
            "<methodResponse><params><param><value><string>" + new string('x', 200) + "</string></value></param></params></methodResponse>"), 100));
    }
}

/// <summary>A stalled rTorrent costs each card one wait of its own, and only one call reaches it.</summary>
public sealed class RTorrentStallTests : IDisposable
{
    private readonly ManualTimers _waits = new();
    private readonly DownloaderTestApp _app;

    public RTorrentStallTests() =>
        _app = new(TimeSpan.FromMinutes(2), services => services.AddSingleton(provider =>
            new DownloaderSessions(_waits, provider.GetRequiredService<IOptions<IntegrationHttpOptions>>())));

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Concurrent_cards_share_the_stalled_call_and_each_ends_after_its_own_wait()
    {
        await _app.SetUpAsync("rtorrent", new RTorrentSettings { Url = FakeRTorrent.BaseUrl, Username = FakeRTorrent.Username },
            RTorrentSettings.PasswordSecret, FakeRTorrent.Password);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.RTorrent.Hold = hold;
        using var user = await _app.UserAsync();
        try
        {
            var loads = Enumerable.Range(0, 4).Select(_ => DownloaderTestApp.DataAsync(user, "rtorrent")).ToList();
            await _app.RTorrent.Held.WaitAsync(DownloaderTestApp.Cancel);
            await _waits.WaitForTimersAsync(4, DownloaderTestApp.Cancel);
            Assert.DoesNotContain(loads, load => load.IsCompleted);
            _waits.FireAll();
            var cards = await Task.WhenAll(loads);

            Assert.All(cards, card => Assert.Equal(HttpStatusCode.BadGateway, card.Status));
            Assert.False(hold.Task.IsCompleted);
            Assert.Equal(1, _app.RTorrent.Calls);
        }
        finally
        {
            hold.TrySetResult();
        }
    }
}
