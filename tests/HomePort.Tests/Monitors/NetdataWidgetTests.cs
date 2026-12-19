using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations.Netdata;
using HomePort.Web.Auth;
using HomePort.Web.Homepage.Widgets.Netdata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Monitors;

public sealed class NetdataWidgetTests : IDisposable
{
    private const string Type = NetdataWidget.TypeId;
    private const string CompatPath = "/api/v2/homepage/netdata/data";

    private readonly MonitorTestApp _app = new(NetdataFeed.ClientName, TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Netdata's array format answers newest first; these are made-up values per chart.
    public NetdataWidgetTests() => _app.Upstream.Respond = request =>
        System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["chart"] switch
        {
            "system.cpu" => FakeUpstream.Json("[42.5, 30, null, 20]"),
            "system.ram" => FakeUpstream.Json("[75, 74]"),
            "system.net" => FakeUpstream.Json("[2500, 5000, 1000]"),
            "net.eth0" => FakeUpstream.Json("[500]"),
            "system.io" => FakeUpstream.Status(HttpStatusCode.InternalServerError),
            _ => FakeUpstream.Status(HttpStatusCode.NotFound),
        };

    public void Dispose() => _app.Dispose();

    private async Task SetUpAsync(string url = "http://netdata.test:19999", JsonObject? custom = null, params NetdataChartSettings[] charts)
    {
        await _app.AddItemAsync(Type);
        await _app.SaveAsync(NetdataSettings.Section, new NetdataSettings { Url = url, Custom = custom ?? [] });
        for (var i = 0; i < charts.Length; i++)
        {
            await _app.SaveAsync(NetdataChartSettings.SectionFor(i + 1), charts[i]);
        }
    }

    private static NetdataChartSettings Chart(string data, string chart = "", string colour = "", bool enabled = true, Action<NetdataChartSettings>? change = null)
    {
        var settings = new NetdataChartSettings { Enabled = enabled, Data = data, Chart = chart, Colour = colour };
        change?.Invoke(settings);
        return settings;
    }

    [Fact]
    public async Task The_gate_needs_the_url_and_nothing_is_queried_before()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageNetdataEnabled module is not enabled");

        await SetUpAsync(url: string.Empty);
        using var user = await _app.UserAsync();
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "netdataURL was not supplied");
        Assert.Equal(HttpStatusCode.Unauthorized, (await MonitorTestApp.CardAsync(guest, Type)).Status);
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_draws_each_enabled_slot_with_server_computed_geometry()
    {
        await SetUpAsync(charts:
        [
            Chart("cpu", "gauge", "#F80"),
            Chart("ram", "easypiechart", "14b8a6", change: c => { c.Title = "Memory"; c.Size = "lg"; c.Sm = false; }),
            Chart("net-out", "line", "red\" onload=\"alert(1)"),
            Chart("cpu", enabled: false),
            Chart("disk-write"),
            Chart("no-such-data"),
        ]);
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var charts = JsonElement.Parse(body).GetProperty("charts").EnumerateArray().ToList();
        Assert.Equal(["CPU", "Memory", "Network out", "Disk write", "no-such-data"], charts.Select(c => c.GetProperty("title").GetString()));

        var cpu = charts[0];
        Assert.Equal(("42.5%", true, "#ff8800"), (cpu.GetProperty("value").GetString(), cpu.GetProperty("gauge").GetBoolean(), cpu.GetProperty("colour").GetString()));
        Assert.Equal(NetdataGraphics.Gauge(0.425), cpu.GetProperty("arc").GetString());

        var ram = charts[1];
        Assert.Equal(("75.0%", true, "#14b8a6"), (ram.GetProperty("value").GetString(), ram.GetProperty("ring").GetBoolean(), ram.GetProperty("colour").GetString()));
        Assert.Equal(NetdataGraphics.Ring(0.75), ram.GetProperty("arc").GetString());
        Assert.True(ram.GetProperty("large").GetBoolean() && ram.GetProperty("hideSm").GetBoolean() && !ram.GetProperty("hideMd").GetBoolean());

        // Netdata's kilobits: 2500 kbit/s; the line runs oldest to newest against the window's peak.
        var net = charts[2];
        Assert.Equal(("2.5 Mbit/s", true, NetdataCard.DefaultColour), (net.GetProperty("value").GetString(), net.GetProperty("line").GetBoolean(), net.GetProperty("colour").GetString()));
        Assert.Equal("M 0,30.8 L 50,2 L 100,20", net.GetProperty("points").GetString());

        Assert.Equal("No data.", charts[3].GetProperty("problem").GetString());
        Assert.Equal("Unknown data: check this chart's settings.", charts[4].GetProperty("problem").GetString());
        Assert.Equal(JsonValueKind.Null, charts[4].GetProperty("value").ValueKind);

        var paths = _app.Upstream.Paths;
        Assert.Equal(4, paths.Count);
        Assert.Contains("/api/v1/data?chart=system.ram&dimensions=used&after=-120&before=0&points=24&group=average&format=array&options=abs%2Cpercentage", paths);
        Assert.Contains("/api/v1/data?chart=system.cpu&after=-120&before=0&points=24&group=average&format=array&options=abs", paths);
    }

    [Fact]
    public async Task Custom_charts_are_queried_as_defined_and_compat_reports_values()
    {
        var custom = new JsonObject
        {
            ["wan"] = new JsonObject { ["chart"] = "net.eth0", ["dimensions"] = "received|sent", ["units"] = "kilobits/s", ["max"] = 1000 },
            ["bad"] = new JsonObject { ["chart"] = "x&chart=other" },
        };
        await SetUpAsync(custom: custom, charts: [Chart("wan", "gauge"), Chart("bad")]);
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, CompatPath);

        result.AssertSuccess(null);
        var slots = result.Data.EnumerateArray().ToList();
        Assert.Equal((1, "wan", 500.0, "kilobits/s", 1000.0, 50.0), (slots[0].GetProperty("slot").GetInt32(), slots[0].GetProperty("data").GetString(),
            slots[0].GetProperty("value").GetDouble(), slots[0].GetProperty("units").GetString(), slots[0].GetProperty("max").GetDouble(), slots[0].GetProperty("percent").GetDouble()));
        Assert.Equal(JsonValueKind.Null, slots[1].GetProperty("value").ValueKind);
        Assert.Equal("/api/v1/data?chart=net.eth0&dimensions=received%7Csent&after=-120&before=0&points=24&group=average&format=array&options=abs", Assert.Single(_app.Upstream.Paths));
    }

    [Fact]
    public async Task Points_without_data_keep_their_place_and_the_current_value_is_the_newest_with_data()
    {
        _app.Upstream.Respond = request =>
            System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["chart"] switch
            {
                "system.cpu" => FakeUpstream.Json("[null, null, 50, 40]"),
                _ => FakeUpstream.Json("[2500, null, 5000, 1000]"),
            };
        await SetUpAsync(charts: [Chart("cpu", "gauge"), Chart("net-out", "line")]);
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var charts = JsonElement.Parse(body).GetProperty("charts").EnumerateArray().ToList();
        // Netdata hadn't filled its newest points yet: the CPU's current value is the 50% before them, not "no value" or 0.
        Assert.Equal(("50.0%", JsonValueKind.Null, NetdataGraphics.Gauge(0.5)), (charts[0].GetProperty("value").GetString(),
            charts[0].GetProperty("problem").ValueKind, charts[0].GetProperty("arc").GetString()));
        // Oldest first: 1000, 5000, a gap, then 2500 alone (a dot), at their own times.
        Assert.Equal("2.5 Mbit/s", charts[1].GetProperty("value").GetString());
        Assert.Equal("M 0,30.8 L 33.33,2 M 100,20 L 100,20", charts[1].GetProperty("points").GetString());

        compat.AssertSuccess(null);
        var cpu = compat.Data[0];
        Assert.Equal((50.0, 50.0, 100.0), (cpu.GetProperty("value").GetDouble(), cpu.GetProperty("percent").GetDouble(), cpu.GetProperty("max").GetDouble()));
        Assert.Equal((2500.0, 5000.0, 50.0), (compat.Data[1].GetProperty("value").GetDouble(), compat.Data[1].GetProperty("max").GetDouble(),
            compat.Data[1].GetProperty("percent").GetDouble()));
    }

    [Fact]
    public async Task Only_when_every_query_fails_does_the_card_fail()
    {
        await SetUpAsync(charts: [Chart("disk-read"), Chart("disk-write")]);
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, NetdataCompat.ConnectionError);
    }

    [Fact]
    public async Task Unreachable_and_stalled_netdata_fail_fast_without_leaking()
    {
        _app.Upstream.Down = true;
        await SetUpAsync(charts: [Chart("cpu")]);
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, NetdataCompat.ConnectionError);
        _app.AssertNotLogged();

        using var stalled = new MonitorTestApp(NetdataFeed.ClientName, TimeSpan.FromSeconds(1));
        stalled.Upstream.StallBody = true;
        await stalled.AddItemAsync(Type);
        await stalled.SaveAsync(NetdataSettings.Section, new NetdataSettings { Url = "http://netdata.test" });
        await stalled.SaveAsync(NetdataChartSettings.SectionFor(1), Chart("cpu"));
        using var viewer = await stalled.UserAsync();
        // The body never ends, so answering at all means HomePort gave up reading it.
        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(viewer, Type)).Status);
        Assert.True(stalled.Upstream.StalledReadsCancelled > 0);
    }

    [Theory]
    [InlineData("{\"not\": \"an array\"}")]
    [InlineData("[\"text\", {}, 1e999]")]
    [InlineData("<html>")]
    public async Task Junk_answers_are_no_data(string body)
    {
        _app.Upstream.Respond = _ => FakeUpstream.Json(body);
        await SetUpAsync(charts: [Chart("cpu")]);
        using var user = await _app.UserAsync();

        var (status, card) = await MonitorTestApp.CardAsync(user, Type);

        Assert.True(status is HttpStatusCode.BadGateway or HttpStatusCode.OK);
        if (status == HttpStatusCode.OK)
        {
            Assert.Equal("No data.", JsonElement.Parse(card).GetProperty("charts")[0].GetProperty("problem").GetString());
        }
    }

    [Fact]
    public void Geometry_stays_inside_the_view_boxes()
    {
        Assert.Equal(string.Empty, NetdataGraphics.Gauge(0));
        Assert.Equal("M 10 52 A 40 40 0 0 1 50 12", NetdataGraphics.Gauge(0.5));
        Assert.Equal("M 10 52 A 40 40 0 0 1 90 52", NetdataGraphics.Gauge(7));
        Assert.Equal("M 50 10 A 40 40 0 1 1 10 50", NetdataGraphics.Ring(0.75));
        Assert.StartsWith("M 50 10 A 40 40 0 1 1 49.97", NetdataGraphics.Ring(1), StringComparison.Ordinal);
        Assert.Equal(string.Empty, NetdataGraphics.Ring(double.NaN));
        Assert.Equal("M 0,2 L 100,2", NetdataGraphics.Line([5], 1));
        Assert.Equal("M 0,38 L 100,38", NetdataGraphics.Line([-3, 0], 0));
    }

    [Fact]
    public async Task Saving_keeps_the_admins_connection_and_custom_charts_from_co_admins()
    {
        await SetUpAsync(custom: new JsonObject { ["wan"] = new JsonObject { ["chart"] = "net.eth0" } });
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var time = services.GetRequiredService<TimeProvider>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);
        var slots = Enumerable.Range(1, NetdataChartSettings.Slots).Select(i => Chart(i == 1 ? "wan" : "cpu", enabled: i <= 2)).ToList();

        Assert.Null(await NetdataAdmin.SaveAsync(db, store, time, coAdmin,
            new NetdataSettings { Url = "http://evil.test", DisableCertCheck = true, RefreshMs = 15_000 }, "{}", slots, Cancel));
        var saved = await store.GetAsync<NetdataSettings>(NetdataSettings.Section, Cancel);
        Assert.Equal(("http://netdata.test:19999", false, 15_000, true), (saved.Url, saved.DisableCertCheck, saved.RefreshMs, saved.Custom.ContainsKey("wan")));
        Assert.True((await store.GetAsync<NetdataChartSettings>(NetdataChartSettings.SectionFor(2), Cancel)).Enabled);

        Assert.NotNull(await NetdataAdmin.SaveAsync(db, store, time, admin, saved, """{"x": {"chart": "a b"}}""", slots, Cancel));
        Assert.NotNull(await NetdataAdmin.SaveAsync(db, store, time, admin, saved, """{"x": 1, "x": 2}""", slots, Cancel));
        Assert.NotNull(await NetdataAdmin.SaveAsync(db, store, time, admin, saved, "[]", slots, Cancel));
        Assert.NotNull(await NetdataAdmin.SaveAsync(db, store, time, admin, saved, "{}", slots.Take(3).ToList(), Cancel));
        Assert.Null(await NetdataAdmin.SaveAsync(db, store, time, admin, saved, "", slots, Cancel));
        Assert.Empty((await store.GetAsync<NetdataSettings>(NetdataSettings.Section, Cancel)).Custom);

        var test = await NetdataAdmin.TestAsync(services, admin, saved, "", slots, Cancel);
        Assert.Equal((true, "Connected. 1 of 2 chart(s) returned data."), test);
    }

    [Theory]
    [InlineData("""{"1": {"url": "http://netdata.lan", "title": "Organizr shape"}}""")]
    [InlineData("""{"wan": {"chart": "net.eth0"}, "wan": {"chart": "net.eth1"}}""")]
    public async Task The_settings_page_keeps_an_imported_custom_value_it_doesnt_understand_while_unchanged(string imported)
    {
        await _app.AddItemAsync(Type);
        await _app.SaveAsync(NetdataSettings.Section, new NetdataSettings { Url = "http://netdata.test", Custom = (JsonObject)JsonNode.Parse(imported)! });
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var time = services.GetRequiredService<TimeProvider>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var slots = Enumerable.Range(1, NetdataChartSettings.Slots).Select(_ => Chart("cpu")).ToList();
        var stored = await store.GetAsync<NetdataSettings>(NetdataSettings.Section, Cancel);
        // What the page shows, as a browser sends it back (line breaks as \n).
        var shown = NetdataAdmin.CustomText(stored.Custom).ReplaceLineEndings("\n");

        Assert.Null(await NetdataAdmin.SaveAsync(db, store, time, admin, new NetdataSettings { Url = "http://netdata.test", RefreshMs = 30_000 }, shown, slots, Cancel));

        var saved = await services.GetRequiredService<HomePortDb>().Settings.AsNoTracking().SingleAsync(s => s.Name == NetdataSettings.Section, Cancel);
        Assert.Contains(JsonNode.Parse(imported)!.ToJsonString(), saved.Json, StringComparison.Ordinal);
        Assert.Equal(30_000, (await store.GetAsync<NetdataSettings>(NetdataSettings.Section, Cancel)).RefreshMs);
        // Changed, it has to be charts HomePort can query.
        Assert.NotNull(await NetdataAdmin.SaveAsync(db, store, time, admin, new NetdataSettings { Url = "http://netdata.test" }, shown + "x", slots, Cancel));
    }

    [Fact]
    public void Colours_sizes_and_styles_are_read_leniently_and_safely()
    {
        Assert.Equal("#aabbcc", NetdataCard.Colour("ABC"));
        Assert.Equal("#123456", NetdataCard.Colour(" #123456 "));
        Assert.Equal(NetdataCard.DefaultColour, NetdataCard.Colour("url(javascript:x)"));
        Assert.Equal("ring", NetdataCard.Style("EasyPieChart"));
        Assert.Equal("line", NetdataCard.Style("dygraph"));
        Assert.Equal("gauge", NetdataCard.Style("something"));
        Assert.Equal("1.5 MiB/s", NetdataCard.Format(1536, "KiB/s"));
        Assert.Equal("0.52", NetdataCard.Format(0.523, string.Empty));
        Assert.Null(NetdataMetrics.Find("wan", new JsonObject { ["wan"] = new JsonObject { ["chart"] = "a/../b" } }));
    }
}
