using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.HealthChecks;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.HealthChecks;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Monitors;

public sealed class HealthChecksWidgetTests : IDisposable
{
    private const string ApiKey = "synthetic-hc-key-one";
    private const string SecondKey = "synthetic-hc-key-two";
    private const string Type = HealthChecksWidget.TypeId;
    private const string CompatPath = "/api/v2/homepage/healthchecks";

    // The Management API's list, for made-up checks, including the fields that work as credentials.
    private const string FirstProject = """
        {"checks": [
          {"name": "Backups", "slug": "backups", "tags": "prod nightly", "desc": "Nightly backup job", "grace": 3600, "n_pings": 12,
           "status": "down", "started": false, "last_ping": "2026-12-17T03:00:00+00:00", "next_ping": null,
           "ping_url": "https://hc-ping.example.test/synthetic-ping-uuid", "update_url": "https://hc.example.test/api/v1/checks/synthetic-ping-uuid",
           "pause_url": "https://hc.example.test/api/v1/checks/synthetic-ping-uuid/pause", "unique_key": "synthetic-unique-key"},
          {"name": "Certificates", "slug": "certs", "tags": "prod", "desc": "", "grace": 60, "n_pings": 3, "status": "up", "started": true,
           "last_ping": "2026-12-18T09:00:00+00:00"},
          {"name": "Cleanup", "slug": "cleanup", "tags": "dev", "desc": "", "status": "new", "last_ping": null}
        ]}
        """;

    private const string SecondProject = """{"checks": [{"name": "Mail queue", "slug": "mail", "tags": "prod", "status": "grace", "last_ping": "2026-12-18T08:00:00Z"}]}""";

    private readonly MonitorTestApp _app = new(HealthChecksFeed.ClientName, TimeSpan.FromMinutes(2));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public HealthChecksWidgetTests() => _app.Upstream.Respond = request =>
    {
        var key = request.Headers.TryGetValues("X-Api-Key", out var values) ? values.Single() : null;
        return (request.RequestUri!.Host, key) switch
        {
            ("hc.test", ApiKey) => FakeUpstream.Json(Filtered(FirstProject, request.RequestUri)),
            ("hc2.test", SecondKey) => FakeUpstream.Json(Filtered(SecondProject, request.RequestUri)),
            _ => FakeUpstream.Status(HttpStatusCode.Unauthorized),
        };
    };

    /// <summary>As the API does: only checks that have every <c>tag</c> in the query.</summary>
    private static string Filtered(string project, Uri uri)
    {
        var wanted = System.Web.HttpUtility.ParseQueryString(uri.Query).GetValues("tag") ?? [];
        var checks = JsonNode.Parse(project)!["checks"]!.AsArray()
            .Where(check => wanted.All(tag => ((string?)check!["tags"] ?? string.Empty).Split(' ').Contains(tag)))
            .Select(check => check!.DeepClone());
        return new JsonObject { ["checks"] = new JsonArray([.. checks]) }.ToJsonString();
    }

    public void Dispose() => _app.Dispose();

    private static HealthChecksSettings Settings(Action<HealthChecksSettings>? change = null)
    {
        var settings = new HealthChecksSettings { Url = "https://hc.test/api/v1/checks/" };
        change?.Invoke(settings);
        return settings;
    }

    private async Task SetUpAsync(HealthChecksSettings? settings = null, string? apiKeys = ApiKey, int groupId = GroupLevels.User)
    {
        await _app.AddItemAsync(Type, groupId: groupId);
        await _app.SaveAsync(HealthChecksSettings.Section, settings ?? Settings());
        if (apiKeys is not null)
        {
            await _app.SetSecretAsync(HealthChecksSettings.ApiKeySecret, apiKeys);
        }
    }

    [Fact]
    public async Task The_gate_needs_the_url_and_one_key_per_url()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageHealthChecksEnabled module is not enabled");

        await SetUpAsync(Settings(s => s.Url = "https://hc.test/api/v1/checks/, https://hc2.test/api/v1/checks/"), apiKeys: ApiKey);
        using var user = await _app.UserAsync();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Unauthorized, "User not approved to view this homepage item");
        (await CompatCalls.GetAsync(user, CompatPath + "/prod")).AssertError(HttpStatusCode.UnprocessableEntity, "healthChecksToken was not supplied");

        await _app.SaveAsync(HealthChecksSettings.Section, Settings(s => s.Url = "ftp://hc.test/api/v1/checks/"));
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "healthChecksURL was not supplied");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await MonitorTestApp.CardAsync(user, Type)).Status);
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_shows_checks_worst_first_with_the_configured_tag_filter_and_no_ping_urls()
    {
        await SetUpAsync(Settings(s => { s.Tags = "prod"; s.ShowDesc = true; s.ShowTags = true; }));
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("/api/v1/checks/?tag=prod", Assert.Single(_app.Upstream.Paths));
        var data = JsonElement.Parse(body);
        Assert.Equal("1 up · 1 down", data.GetProperty("summary").GetString());
        var checks = data.GetProperty("checks").EnumerateArray().ToList();
        Assert.Equal(["Backups", "Certificates"], checks.Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(["Down", "Up (running)"], checks.Select(c => c.GetProperty("status").GetString()));
        Assert.Equal("Nightly backup job", checks[0].GetProperty("desc").GetString());
        Assert.Equal(JsonValueKind.Null, checks[1].GetProperty("desc").ValueKind);
        Assert.Equal("prod nightly", checks[0].GetProperty("tags").GetString());
        Assert.Equal("2026-12-17T03:00:00.0000000+00:00", checks[0].GetProperty("lastPing").GetString());
        AssertNoSecrets(body);
    }

    [Fact]
    public async Task Checks_without_pings_say_never_and_tags_split_on_spaces_and_commas()
    {
        await SetUpAsync(Settings(s => s.Tags = "dev"));
        using var user = await _app.UserAsync();

        var (_, body) = await MonitorTestApp.CardAsync(user, Type);

        Assert.Equal("/api/v1/checks/?tag=dev", Assert.Single(_app.Upstream.Paths));
        var cleanup = Assert.Single(JsonElement.Parse(body).GetProperty("checks").EnumerateArray());
        Assert.True(cleanup.GetProperty("never").GetBoolean());
        Assert.Equal(["dev", "nightly", "prod"], new HealthChecksSettings { Tags = "dev, nightly prod" }.TagList());
    }

    [Fact]
    public async Task Several_projects_are_read_with_their_own_keys_and_merged()
    {
        await SetUpAsync(Settings(s => s.Url = "https://hc.test/api/v1/checks/,https://hc2.test/api/v1/checks/"), apiKeys: $"{ApiKey}, {SecondKey}");
        using var user = await _app.UserAsync();

        var result = await CompatCalls.GetAsync(user, CompatPath);

        result.AssertSuccess(null);
        Assert.Equal(["Backups", "Certificates", "Cleanup", "Mail queue"], result.Data.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(2, _app.Upstream.Requests.Count);
        Assert.Contains(_app.Upstream.Requests, r => r.RequestUri!.Host == "hc2.test" && r.Headers.GetValues("X-Api-Key").Single() == SecondKey);
        AssertNoSecrets(result.Data.GetRawText());
    }

    [Fact]
    public async Task Path_tags_only_filter_what_was_fetched_and_are_bounded()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var prod = await CompatCalls.GetAsync(user, CompatPath + "/prod");
        var both = await CompatCalls.GetAsync(user, CompatPath + "/prod+nightly");
        var none = await CompatCalls.GetAsync(user, CompatPath + "/nothing-has-this");
        var tooMany = await CompatCalls.GetAsync(user, CompatPath + "/" + string.Join(',', Enumerable.Range(0, 11).Select(i => $"t{i}")));

        Assert.Equal(["Backups", "Certificates"], prod.Data.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(["Backups"], both.Data.EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Empty(none.Data.EnumerateArray());
        tooMany.AssertError(HttpStatusCode.UnprocessableEntity, HealthChecksCompat.InvalidTags);
        // Whatever the path says, HomePort asked healthchecks once, for the configured (empty) filter.
        Assert.Equal("/api/v1/checks/", Assert.Single(_app.Upstream.Paths));
        var first = prod.Data[0];
        Assert.Equal(("down", "prod nightly", 12, "2026-12-17T03:00:00.0000000+00:00"),
            (first.GetProperty("status").GetString(), first.GetProperty("tags").GetString(), first.GetProperty("n_pings").GetInt32(), first.GetProperty("last_ping").GetString()));
        Assert.False(first.TryGetProperty("ping_url", out _));
    }

    [Fact]
    public async Task Failures_are_a_line_for_a_refused_key_and_502_or_an_error_envelope_otherwise()
    {
        await SetUpAsync(apiKeys: "synthetic-wrong-key");
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, Type);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, HealthChecksCompat.ConnectionError);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Healthchecks didn't accept the API key.", JsonElement.Parse(body).GetProperty("problem").GetString());
        Assert.Equal(HomepageCardFailure.Credentials, JsonElement.Parse(body).GetProperty("failure").GetString());
    }

    [Theory]
    [InlineData("""{"checks": [{"name": "a", "name": "b"}]}""", false)]
    [InlineData("""{"checks": "nope"}""", true)]
    [InlineData("[1, 2, 3]", true)]
    [InlineData("{not json", true)]
    public async Task Junk_answers_are_unreadable_not_a_crash(string json, bool unreadable)
    {
        _app.Upstream.Respond = _ => FakeUpstream.Json(json);
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, _) = await MonitorTestApp.CardAsync(user, Type);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        if (unreadable)
        {
            Assert.Equal(HttpStatusCode.BadGateway, status);
            compat.AssertError(HttpStatusCode.Conflict, HealthChecksCompat.ConnectionError);
        }
        else
        {
            // A repeated property is still a readable document; the first value is used.
            Assert.Equal(HttpStatusCode.OK, status);
            compat.AssertSuccess(null);
        }
    }

    [Fact]
    public async Task An_unreachable_or_stalled_api_never_holds_the_request_or_leaks_its_error()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, Type)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, HealthChecksCompat.ConnectionError);
        _app.AssertNotLogged(ApiKey);

        using var stalled = new MonitorTestApp(HealthChecksFeed.ClientName, TimeSpan.FromSeconds(1));
        stalled.Upstream.StallBody = true;
        await stalled.AddItemAsync(Type);
        await stalled.SaveAsync(HealthChecksSettings.Section, Settings());
        await stalled.SetSecretAsync(HealthChecksSettings.ApiKeySecret, ApiKey);
        using var viewer = await stalled.UserAsync();
        // The body never ends, so answering at all means HomePort gave up reading it.
        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(viewer, Type)).Status);
        Assert.True(stalled.Upstream.StalledReadsCancelled > 0);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    public async Task A_corrupt_compressed_body_through_the_real_handler_is_no_body(string encoding)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(Cancel);
            var stream = connection.GetStream();
            var buffer = new byte[8192];
            var received = string.Empty;
            while (!received.Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, Cancel);
                if (read == 0)
                {
                    return;
                }

                received += System.Text.Encoding.ASCII.GetString(buffer, 0, read);
            }

            byte[] junk = [.. "definitely not compressed"u8, 0xFF, 0x00, 0x13, 0x37, 0xFE];
            var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: {encoding}\r\nContent-Length: {junk.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head), Cancel);
            await stream.WriteAsync(junk, Cancel);
        }, Cancel);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddIntegrationClient(HealthChecksFeed.ClientName);
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IntegrationClients>()
            .Create<HealthChecksClient>(HealthChecksFeed.ClientName, IntegrationServer.Create($"http://127.0.0.1:{port}/api/v1/checks/")!);

        var answer = await client.GetChecksAsync(ApiKey, [], Cancel);

        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Null(answer.Checks);
        await server;
    }

    [Fact]
    public async Task Saving_keeps_the_keys_only_for_the_same_urls_and_co_admins_keep_the_admins_connection()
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
        var two = Settings(s => s.Url = "https://hc.test/api/v1/checks/,https://hc2.test/api/v1/checks/");

        Assert.Equal(HealthChecksAdmin.ReenterApiKey, (await HealthChecksAdmin.SaveAsync(db, store, secrets, time, admin, two, SecretStore.Masked, Cancel))?.Message);
        Assert.Equal(HealthChecksAdmin.ReenterApiKey, (await HealthChecksAdmin.TestAsync(services, admin, two, null, Cancel)).Message);
        Assert.NotNull(await HealthChecksAdmin.SaveAsync(db, store, secrets, time, admin, two, "only-one-synthetic-key", Cancel));
        Assert.Null(await HealthChecksAdmin.SaveAsync(db, store, secrets, time, admin, Settings(s => s.Url = "https://hc.test/api/v1/checks"), null, Cancel));

        Assert.Null(await HealthChecksAdmin.SaveAsync(db, store, secrets, time, coAdmin, Settings(s => { s.Url = "https://evil.test/"; s.Tags = "prod"; }), "", Cancel));
        var saved = await store.GetAsync<HealthChecksSettings>(HealthChecksSettings.Section, Cancel);
        Assert.Equal(("https://hc.test/api/v1/checks", "prod"), (saved.Url, saved.Tags));
        Assert.Equal(ApiKey, await secrets.GetAsync(HealthChecksSettings.ApiKeySecret, Cancel));

        Assert.Equal((true, "Connected. 2 check(s) match."), await HealthChecksAdmin.TestAsync(services, coAdmin, saved, SecretStore.Masked, Cancel));
        Assert.Null(await HealthChecksAdmin.SaveAsync(db, store, secrets, time, admin, two, $"{ApiKey},{SecondKey}", Cancel));
        Assert.Equal($"{ApiKey},{SecondKey}", await secrets.GetAsync(HealthChecksSettings.ApiKeySecret, Cancel));
    }

    private static void AssertNoSecrets(string text)
    {
        foreach (var secret in new[] { ApiKey, SecondKey, "synthetic-ping-uuid", "synthetic-unique-key" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }
}
