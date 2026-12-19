using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.OctoPrint;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Octoprint;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Indexers;

public sealed class OctoprintWidgetTests : IDisposable
{
    private const string ApiKey = "SYNTHETIC0OCTOPRINT0KEY";
    private const string CompatPath = "/api/v2/homepage/octoprint/data";
    private const string Type = OctoprintWidget.TypeId;

    // OctoPrint's /api/job and /api/printer as its REST docs describe them, for a made-up print.
    private const string Job = """
        {"job": {"file": {"name": "benchy.gcode", "display": "Benchy (0.2 mm).gcode", "path": "folder/benchy.gcode", "origin": "local", "size": 1468987},
                 "estimatedPrintTime": 8811, "user": "synthetic-printer-owner"},
         "progress": {"completion": 42.7, "filepos": 337942, "printTime": 4320, "printTimeLeft": 2280, "printTimeLeftOrigin": "estimate"},
         "state": "Printing"}
        """;

    private const string Printer = """
        {"temperature": {"tool0": {"actual": 214.8, "target": 215.0, "offset": 0}, "bed": {"actual": 59.6, "target": 60.0, "offset": 0}},
         "state": {"text": "Printing", "flags": {"operational": true, "paused": false, "printing": true, "pausing": false, "cancelling": false,
                   "sdReady": true, "error": false, "ready": false, "closedOrError": false}}}
        """;

    private readonly MonitorTestApp _app = new(OctoprintFeed.ClientName, TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public OctoprintWidgetTests()
    {
        _app.Upstream.Respond = request =>
            request.Headers.TryGetValues("X-Api-Key", out var keys) && keys.Single() == ApiKey
                ? request.RequestUri!.PathAndQuery switch
                {
                    "/octo/api/job" => FakeUpstream.Json(Job),
                    "/octo/api/printer?exclude=sd" => FakeUpstream.Json(Printer),
                    _ => FakeUpstream.Status(HttpStatusCode.NotFound),
                }
                // OctoPrint answers a key it doesn't know with 403.
                : FakeUpstream.Status(HttpStatusCode.Forbidden);
        // The cached reading can't run out between a test's requests: its clock stands still.
        _app.Configure = services => services.AddSingleton(new UpstreamCache<OctoprintReading>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }));
    }

    public void Dispose() => _app.Dispose();

    private static OctoPrintSettings Settings(Action<OctoPrintSettings>? change = null)
    {
        var settings = new OctoPrintSettings { Url = "http://octopi.test/octo/" };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(OctoPrintSettings? settings = null, string? apiKey = ApiKey, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(OctoPrintSettings.Section, settings ?? Settings());
        if (apiKey is not null)
        {
            await _app.SetSecretAsync(OctoPrintSettings.ApiKeySecret, apiKey);
        }
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_octoprint()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageOctoprintEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), apiKey: null, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Unauthorized, (await MonitorTestApp.CardAsync(guest, Type)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "octoprintURL was not supplied");
        await _app.SaveAsync(OctoPrintSettings.Section, Settings());
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "octoprintToken was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_shows_the_job_progress_times_and_temperatures_and_no_key()
    {
        await SetUpAsync(Settings(s => s.Header = "Workshop printer"));
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Workshop printer", data.GetProperty("title").GetString());
        Assert.Equal(("Printing", true, false), (data.GetProperty("state").GetString(), data.GetProperty("ok").GetBoolean(), data.GetProperty("offline").GetBoolean()));
        Assert.Equal("Benchy (0.2 mm).gcode", data.GetProperty("file").GetString());
        Assert.Equal((42.7, "42%"), (data.GetProperty("progress").GetDouble(), data.GetProperty("progressText").GetString()));
        Assert.Equal(("1 h 12 min", "38 min"), (data.GetProperty("elapsed").GetString(), data.GetProperty("left").GetString()));
        var temperatures = data.GetProperty("temperatures").EnumerateArray().ToList();
        Assert.Equal(["Hotend", "Bed"], temperatures.Select(t => t.GetProperty("name").GetString()));
        Assert.Equal(("214.8 °C", "215 °C"), (temperatures[0].GetProperty("actual").GetString(), temperatures[0].GetProperty("target").GetString()));
        Assert.Equal("Bed: 59.6 °C, target 60 °C", temperatures[1].GetProperty("label").GetString());
        Assert.All(_app.Upstream.Requests, r => Assert.Equal(ApiKey, r.Headers.GetValues("X-Api-Key").Single()));
        Assert.DoesNotContain(ApiKey, body, StringComparison.Ordinal);
        // Who started the print and where the file lives stay on the server.
        Assert.DoesNotContain("synthetic-printer-owner", body, StringComparison.Ordinal);
        Assert.DoesNotContain("folder/benchy", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_printer_connected_is_a_state_not_a_failure()
    {
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/octo/api/job"
            ? FakeUpstream.Json("""{"job": {"file": {"name": null}}, "progress": {"completion": null}, "state": "Offline"}""")
            : FakeUpstream.Status(HttpStatusCode.Conflict);
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal(("Offline", true, false, true), (data.GetProperty("state").GetString(), data.GetProperty("offline").GetBoolean(),
            data.GetProperty("hasJob").GetBoolean(), data.GetProperty("idle").GetBoolean()));
        Assert.False(data.TryGetProperty("failure", out _));
        Assert.Empty(data.GetProperty("temperatures").EnumerateArray());
        compat.AssertSuccess(null);
        Assert.Equal(JsonValueKind.Null, compat.Data.GetProperty("printer").ValueKind);
    }

    [Theory]
    [InlineData(500, "{}")]
    [InlineData(404, "{}")]
    [InlineData(200, "<html>not json</html>")]
    [InlineData(200, """{"temperature": {}}""")]
    public async Task A_printer_answer_other_than_409_that_cant_be_read_fails_the_reading(int status, string printer)
    {
        _app.Upstream.Respond = request => request.RequestUri!.AbsolutePath == "/octo/api/job"
            ? FakeUpstream.Json(Job)
            : new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(printer, System.Text.Encoding.UTF8, "application/json") };
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, OctoprintCompat.ConnectionError);
    }

    [Fact]
    public async Task The_compat_route_returns_octoprints_shapes_and_shares_one_reading()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, CompatPath);
        await MonitorTestApp.CardAsync(user, Type);

        result.AssertSuccess(null);
        var job = result.Data.GetProperty("job");
        Assert.Equal("Printing", job.GetProperty("state").GetString());
        Assert.Equal(42.7, job.GetProperty("progress").GetProperty("completion").GetDouble());
        Assert.Equal(8811, job.GetProperty("job").GetProperty("estimatedPrintTime").GetInt32());
        var printer = result.Data.GetProperty("printer");
        Assert.True(printer.GetProperty("state").GetProperty("flags").GetProperty("printing").GetBoolean());
        Assert.Equal(60.0, printer.GetProperty("temperature").GetProperty("bed").GetProperty("target").GetDouble());
        Assert.Equal("Octoprint", result.Data.GetProperty("options").GetProperty("title").GetString());
        // Two calls to OctoPrint (job and printer) for both requests: the reading is shared.
        Assert.Equal(2, _app.Upstream.Requests.Count);
        Assert.DoesNotContain(ApiKey, result.Data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_key_is_the_cards_credentials_failure_and_409_in_compat()
    {
        await SetUpAsync(apiKey: "SYNTHETIC0WRONG0KEY");
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, OctoprintCompat.KeyError);
    }

    [Fact]
    public async Task An_unreachable_octoprint_gives_502_and_500_without_leaking_the_error()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.DoesNotContain("leaky-detail", body, StringComparison.Ordinal);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, OctoprintCompat.ConnectionError);
        _app.AssertNotLogged(ApiKey);
    }

    [Fact]
    public async Task A_stalled_body_times_out_instead_of_holding_the_request()
    {
        _app.RequestTimeout = TimeSpan.FromSeconds(1);
        _app.Upstream.StallBody = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        // The body never ends, so answering at all means HomePort gave up reading it.
        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        Assert.True(_app.Upstream.StalledReadsCancelled > 0);
    }

    [Fact]
    public async Task Saving_keeps_the_key_only_for_the_same_connection_and_co_admins_only_change_the_look()
    {
        await SetUpAsync();
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        var time = services.GetRequiredService<TimeProvider>();
        var admin = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        var coAdmin = new CurrentUser(2, "co", GroupLevels.CoAdmin, null);

        Assert.Equal(OctoprintAdmin.ReenterApiKey,
            (await OctoprintAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel))?.Message);
        Assert.Equal(OctoprintAdmin.ReenterApiKey,
            (await OctoprintAdmin.TestAsync(services, admin, Settings(s => s.DisableCertCheck = true), SecretStore.Masked, Cancel)).Message);
        Assert.Empty(_app.Upstream.Requests);

        Assert.Null(await OctoprintAdmin.SaveAsync(db, store, secrets, time, coAdmin,
            Settings(s => { s.Url = "http://evil.test"; s.Header = "Printer"; }), "SYNTHETIC0CO0ADMIN", Cancel));
        var saved = await store.GetAsync<OctoPrintSettings>(OctoPrintSettings.Section, Cancel);
        Assert.Equal(("http://octopi.test/octo/", "Printer"), (saved.Url, saved.Header));
        Assert.Equal(ApiKey, await secrets.GetAsync(OctoPrintSettings.ApiKeySecret, Cancel));

        var ok = await OctoprintAdmin.TestAsync(services, admin, Settings(), SecretStore.Masked, Cancel);
        Assert.Equal((true, "Connected. OctoPrint says: Printing."), ok);
        Assert.NotNull(await OctoprintAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.RefreshMs = 1000), SecretStore.Masked, Cancel));
        Assert.Single(await _app.Factory.AuditAsync("homepage.update"));
    }
}
