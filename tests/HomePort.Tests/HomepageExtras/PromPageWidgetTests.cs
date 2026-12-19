using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.PromPage;
using HomePort.Tests.Monitors;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.PromPage;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.HomepageExtras;

public sealed class PromPageWidgetTests : IDisposable
{
    private const string Token = "synthetic-prompage-token";
    private const string CompatPath = "/api/v2/homepage/prompage/data";
    private const string Type = PromPageWidget.TypeId;

    // PromPage's /api/services answer as its public source writes it, for made-up services.
    private const string Services = """
        {"services": [
          {"name": "Postgres", "group": "Infra", "status": true, "uptime": 99.991},
          {"name": "Web", "group": "default", "status": false, "uptime": 87.5},
          {"name": "Mail", "group": "Infra", "status": true, "uptime": 100}
        ]}
        """;

    private readonly MonitorTestApp _app = new(PromPageFeed.ClientName, TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public PromPageWidgetTests()
    {
        _app.Upstream.Respond = request =>
            request.RequestUri!.AbsolutePath == "/status/api/services" && request.Headers.Authorization?.ToString() == "Bearer " + Token
                ? FakeUpstream.Json(Services)
                : FakeUpstream.Status(HttpStatusCode.Unauthorized);
        _app.Configure = services => services.AddSingleton(new UpstreamCache<PromPageReading>(new ManualTimers { StoppedAt = DateTimeOffset.UtcNow }));
    }

    public void Dispose() => _app.Dispose();

    private static PromPageSettings Settings(Action<PromPageSettings>? change = null)
    {
        var settings = new PromPageSettings { Url = "http://prompage.test:3000/status" };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(PromPageSettings? settings = null, string? token = Token, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(PromPageSettings.Section, settings ?? Settings());
        if (token is not null)
        {
            await _app.SetSecretAsync(PromPageSettings.TokenSecret, token);
        }
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_prompage()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepagePromPageEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = string.Empty), groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);

        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "promPageURL was not supplied");
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_lists_services_down_first_with_uptime_and_never_the_token()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.Equal("Status Page", data.GetProperty("title").GetString());
        Assert.Equal("1 of 3 down", data.GetProperty("summary").GetString());
        var services = data.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(["Web", "Postgres", "Mail"], services.Select(s => s.GetProperty("name").GetString()));
        Assert.Equal(["87.5%", "99.99%", "100%"], services.Select(s => s.GetProperty("uptime").GetString()));
        Assert.Equal(JsonValueKind.Null, services[0].GetProperty("group").ValueKind);
        Assert.Equal("Infra", services[1].GetProperty("group").GetString());
        Assert.DoesNotContain(Token, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_compat_route_returns_prompages_own_shape_and_options()
    {
        await SetUpAsync(Settings(s => s.ShowUptime = false));
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, CompatPath);

        result.AssertSuccess(null);
        var first = result.Data.GetProperty("services")[0];
        Assert.Equal(("Postgres", "Infra", true, 99.991), (first.GetProperty("name").GetString(), first.GetProperty("group").GetString(),
            first.GetProperty("status").GetBoolean(), first.GetProperty("uptime").GetDouble()));
        Assert.False(result.Data.GetProperty("options").GetProperty("showUptime").GetBoolean());
        Assert.DoesNotContain(Token, result.Data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_token_is_a_credentials_failure_on_the_card_and_409_in_compat()
    {
        await SetUpAsync(token: "wrong-synthetic-token");
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, PromPageCompat.ConnectionError);
    }

    [Fact]
    public async Task An_unreachable_prompage_gives_502_and_500()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, PromPageCompat.ConnectionError);
        _app.AssertNotLogged(Token);
    }

    [Fact]
    public async Task The_token_stays_with_its_address_and_co_admins_cant_change_the_connection()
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

        Assert.Equal(PromPageAdmin.ReenterToken,
            (await PromPageAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.Url = "http://elsewhere.test"), SecretStore.Masked, Cancel))?.Message);
        Assert.Equal(PromPageAdmin.ReenterToken,
            (await PromPageAdmin.TestAsync(services, admin, Settings(s => s.DisableCertCheck = true), SecretStore.Masked, Cancel)).Message);
        Assert.Empty(_app.Upstream.Requests);

        Assert.Null(await PromPageAdmin.SaveAsync(db, store, secrets, time, coAdmin, Settings(s => { s.Url = "http://evil.test"; s.Header = "Status"; }), "co-admin-token", Cancel));
        var saved = await store.GetAsync<PromPageSettings>(PromPageSettings.Section, Cancel);
        Assert.Equal(("http://prompage.test:3000/status", "Status"), (saved.Url, saved.Header));
        Assert.Equal(Token, await secrets.GetAsync(PromPageSettings.TokenSecret, Cancel));
        Assert.Equal((true, "Connected. PromPage reports 3 service(s)."), await PromPageAdmin.TestAsync(services, admin, Settings(), SecretStore.Masked, Cancel));
    }
}
