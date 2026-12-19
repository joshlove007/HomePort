using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Monitorr;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Monitorr;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.HomepageExtras;

public sealed class MonitorrWidgetTests : IDisposable
{
    private const string CompatPath = "/api/v2/homepage/monitorr/data";
    private const string Type = MonitorrWidget.TypeId;

    // Monitorr's loop answer as its public source writes it, for made-up services: one online with a link and a ping, one
    // offline, one unresponsive, one whose link carries a password and one with a javascript: link.
    private const string Loop = """
        <div>
        <div class="col-lg-4"><div id="pingindicator"><div id="pinggreen" class="pingcircle" title="Ping response time: 12 ms"> </div><script type='text/javascript'>console.log('x');</script></div>
        <a class="servicetile" href="https://plex.example.test/web" target="_blank" style="display: block"><div id="serviceimg"><div><img id="plex-service-img" src="assets/img/plex.png" class="serviceimg" alt=plex></div></div>
        <div id="servicetitle"><div>Plex &amp; friends</div></div><div class="btnonline">Online</div></a></div>
        </div>
        <div><div class="col-lg-4"><div class="servicetileoffline"><div id="serviceimg"><div class="offline"><img src="assets/img/nas.png" class="serviceimg imgoffline"></div></div>
        <div id="servicetitleoffline"><div>NAS</div></div><div class="btnoffline">Offline</div></div></div></div>
        <div><div class="col-lg-4"><a class="servicetile" href="https://admin:synthetic-pass@router.example.test/" target="_blank"><div id="servicetitle"><div>Router</div></div><div class="btnunknown">Unresponsive</div></a></div></div>
        <div><div class="col-lg-4"><a class="servicetile" href="javascript:alert(1)" target="_blank"><div id="servicetitle"><div>Sneaky</div></div><div class="btnonline">Online</div></a></div></div>
        <script type='text/javascript'>console.log("Service check complete");</script>
        """;

    private readonly MonitorTestApp _app = new(MonitorrFeed.ClientName, TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public MonitorrWidgetTests()
    {
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/monitorr/assets/php/loop.php"
            ? FakeUpstream.Text(Loop, "text/html")
            : FakeUpstream.Status(HttpStatusCode.NotFound);
        _app.Configure = services => services.AddSingleton(new UpstreamCache<MonitorrReading>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }));
    }

    public void Dispose() => _app.Dispose();

    private static MonitorrSettings Settings(Action<MonitorrSettings>? change = null)
    {
        var settings = new MonitorrSettings { Url = "http://monitorr.test/monitorr" };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(MonitorrSettings? settings = null, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(MonitorrSettings.Section, settings ?? Settings());
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_monitorr()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageMonitorrEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await MonitorTestApp.CardAsync(guest, Type)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "monitorrURL was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_lists_services_worst_first_with_only_safe_links()
    {
        await SetUpAsync(Settings(s => s.Header = "Services"));
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Services", data.GetProperty("title").GetString());
        Assert.Equal("2 online · 1 offline · 1 unresponsive", data.GetProperty("summary").GetString());
        var services = data.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(["NAS", "Router", "Plex & friends", "Sneaky"], services.Select(s => s.GetProperty("name").GetString()));
        Assert.Equal(["Offline", "Unresponsive", "Online", "Online"], services.Select(s => s.GetProperty("status").GetString()));
        Assert.Equal("https://plex.example.test/web", services[2].GetProperty("link").GetString());
        Assert.Equal("12 ms", services[2].GetProperty("ping").GetString());
        // A link with a password in it, or one that isn't http(s), is dropped; Monitorr's scripts never get through.
        Assert.Equal(JsonValueKind.Null, services[1].GetProperty("link").ValueKind);
        Assert.Equal(JsonValueKind.Null, services[3].GetProperty("link").ValueKind);
        Assert.DoesNotContain("synthetic-pass", body, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("console.log", body, StringComparison.Ordinal);
        Assert.Equal("/monitorr/assets/php/loop.php", Assert.Single(_app.Upstream.Paths));
    }

    [Fact]
    public async Task The_compat_route_returns_services_and_options_and_shares_one_fetch()
    {
        await SetUpAsync(Settings(s => s.Compact = true));
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, CompatPath);
        await MonitorTestApp.CardAsync(user, Type);

        result.AssertSuccess(null);
        var services = result.Data.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(4, services.Count);
        Assert.Equal(("Plex & friends", "online", "Online", 12), (services[0].GetProperty("name").GetString(), services[0].GetProperty("status").GetString(),
            services[0].GetProperty("statusText").GetString(), services[0].GetProperty("ping").GetInt32()));
        Assert.True(result.Data.GetProperty("options").GetProperty("compact").GetBoolean());
        Assert.Equal("Monitorr", result.Data.GetProperty("options").GetProperty("title").GetString());
        Assert.Single(_app.Upstream.Requests);
    }

    [Fact]
    public async Task An_unreachable_monitorr_gives_502_and_500_without_leaking_the_error()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, MonitorrCompat.ConnectionError);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        _app.AssertNotLogged();
    }

    [Fact]
    public async Task A_page_that_isnt_monitorrs_loop_is_an_unreadable_answer()
    {
        _app.Upstream.Respond = _ => FakeUpstream.Text("<html><body>Welcome to nginx</body></html>", "text/html");
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, MonitorrCompat.ConnectionError);
    }

    [Fact]
    public async Task The_compat_route_refuses_cross_site_browser_requests()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(CompatPath, UriKind.Relative));
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        (await CompatCalls.SendAsync(user, request)).AssertError(HttpStatusCode.Unauthorized, $"Not authorized for current Route: {CompatPath}");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public void The_parser_reads_an_empty_loop_and_refuses_other_pages()
    {
        Assert.Empty(MonitorrClient.Parse("<script>console.log(\"Service check complete\");</script>")!);
        Assert.Null(MonitorrClient.Parse("<html>Login</html>"));
        Assert.Equal(MonitorrClient.MaxServices,
            MonitorrClient.Parse(string.Concat(Enumerable.Repeat("<div class=\"col-lg-4\"><div class=\"btnonline\">Online</div></div>", MonitorrClient.MaxServices + 5)))!.Count);
    }

    [Fact]
    public async Task Co_admins_keep_the_admins_connection_and_saves_are_audited()
    {
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var time = services.GetRequiredService<TimeProvider>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Assert.Null(await MonitorrAdmin.SaveAsync(db, store, time, coAdmin, Settings(s => { s.Url = "http://evil.test"; s.DisableCertCheck = true; s.Header = "Up?"; }), Cancel));
        var saved = await store.GetAsync<MonitorrSettings>(MonitorrSettings.Section, Cancel);
        Assert.Equal(("http://monitorr.test/monitorr", false, "Up?"), (saved.Url, saved.DisableCertCheck, saved.Header));

        Assert.NotNull(await MonitorrAdmin.SaveAsync(db, store, time, admin, Settings(s => s.Url = "ftp://monitorr.test"), Cancel));
        Assert.NotNull(await MonitorrAdmin.SaveAsync(db, store, time, admin, Settings(s => s.RefreshMs = 1000), Cancel));
        Assert.Equal((true, "Connected. Monitorr reports 4 service(s)."), await MonitorrAdmin.TestAsync(services, admin, Settings(), Cancel));
        Assert.Single(await _app.Factory.AuditAsync("homepage.update"));
    }
}
