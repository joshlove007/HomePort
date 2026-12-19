using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Deluge;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Nzbget;
using HomePort.Integrations.Transmission;
using HomePort.Web.Homepage;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Downloaders;

/// <summary>NZBGet, Transmission and Deluge: each app's protocol, filters and what's passed on.</summary>
public sealed class DownloaderClientTests : IDisposable
{
    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static CancellationToken Cancel => DownloaderTestApp.Cancel;

    [Fact]
    public async Task Nzbget_shows_groups_history_and_pause_state_without_parameters_or_paths()
    {
        await _app.SetUpAsync("nzbget", new NzbgetSettings { Url = FakeNzbget.BaseUrl, Username = FakeNzbget.Username }, NzbgetSettings.PasswordSecret, FakeNzbget.Password);
        using var user = await _app.UserAsync();

        var (status, body) = await DownloaderTestApp.DataAsync(user, "nzbget");
        var compat = await CompatCalls.GetAsync(user, "/api/v2/homepage/nzbget/queue");

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        Assert.True(data.GetProperty("paused").GetBoolean());
        Assert.Equal("1.0 MiB/s", data.GetProperty("download").GetString());
        var debian = data.GetProperty("items")[0];
        // 4 GiB in two 32-bit halves, 1 GiB left at 1 MiB/s.
        Assert.Equal((75.0, "4.0 GiB", "17m", "Downloading"),
            (debian.GetProperty("percent").GetDouble(), debian.GetProperty("size").GetString(), debian.GetProperty("eta").GetString(), debian.GetProperty("state").GetString()));
        Assert.Equal("Unpacking", data.GetProperty("items")[2].GetProperty("state").GetString());
        Assert.Equal(["Success", "Failure"], data.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("state").GetString()));
        compat.AssertSuccess(null);
        var group = compat.Data.GetProperty("content").GetProperty("queueItems")[0];
        Assert.Equal(1, group.GetProperty("NZBID").GetInt32());
        Assert.False(group.TryGetProperty("Parameters", out _));
        Assert.False(group.TryGetProperty("DestDir", out _));
        Assert.False(group.TryGetProperty("URL", out _));
        foreach (var text in new[] { body, compat.Data.GetRawText() })
        {
            Assert.DoesNotContain(FakeNzbget.UnpackPassword, text, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-indexer-key", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/downloads", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Nzbget_refusing_the_password_is_a_409()
    {
        await _app.SetUpAsync("nzbget", new NzbgetSettings { Url = FakeNzbget.BaseUrl, Username = FakeNzbget.Username }, NzbgetSettings.PasswordSecret, "wrong-synthetic");
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/nzbget/queue")).AssertError(HttpStatusCode.Conflict, "NZBGet response error - Check credentials");
        Assert.Equal("NZBGet didn't accept the username and password.",
            JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "nzbget")).Body).GetProperty("problem").GetString());
    }

    [Fact]
    public async Task Transmission_does_the_session_handshake_once_and_again_when_the_id_changes()
    {
        await _app.SetUpAsync("transmission", TransmissionAt(), TransmissionSettings.PasswordSecret, FakeTransmission.Password);
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.OK, (await DownloaderTestApp.DataAsync(user, "transmission")).Status);
        Assert.Equal(HttpStatusCode.OK, (await DownloaderTestApp.DataAsync(user, "transmission")).Status);
        Assert.Equal(1, _app.Transmission.Conflicts);
        Assert.Equal(3, _app.Transmission.Requests.Count);
        Assert.All(_app.Transmission.Requests, r => Assert.Equal("POST /transmission/rpc", r));

        _app.Transmission.RotateSession();
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/transmission/queue")).AssertSuccess(null);
        Assert.Equal(2, _app.Transmission.Conflicts);
    }

    [Fact]
    public async Task Transmission_filters_and_passes_on_only_the_fields_asked_for()
    {
        await _app.SetUpAsync("transmission", TransmissionAt(s => { s.HideSeeding = true; s.HideCompleted = true; }), TransmissionSettings.PasswordSecret, FakeTransmission.Password);
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "transmission")).Body);
        var compat = await CompatCalls.GetAsync(user, "/api/v2/homepage/transmission/queue");

        var items = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Debian netinst", "Alpine minirootfs", "Gentoo stage3"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(("Downloading", "2h 3m", "0.50", "linux"),
            (items[0].GetProperty("state").GetString(), items[0].GetProperty("eta").GetString(), items[0].GetProperty("ratio").GetString(), items[0].GetProperty("category").GetString()));
        Assert.Equal("Stopped", items[1].GetProperty("state").GetString());
        Assert.True(items[2].GetProperty("error").GetBoolean());
        Assert.Equal("5 torrents · 1 downloading · 1 seeding", data.GetProperty("summary").GetString());
        Assert.Equal("1.0 MiB/s", data.GetProperty("download").GetString());
        compat.AssertSuccess(null);
        Assert.False(compat.Data.GetProperty("content").GetProperty("historyItems").GetBoolean());
        var torrent = compat.Data.GetProperty("content").GetProperty("queueItems")[0];
        Assert.Equal(1, torrent.GetProperty("id").GetInt32());
        Assert.False(torrent.TryGetProperty("trackers", out _));
        Assert.False(torrent.TryGetProperty("downloadDir", out _));
        Assert.DoesNotContain("synthetic-passkey", compat.Data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Transmission_refusing_the_login_is_not_retried_at_once()
    {
        await _app.SetUpAsync("transmission", TransmissionAt(), TransmissionSettings.PasswordSecret, "wrong-synthetic");
        using var user = await _app.UserAsync();

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/transmission/queue")).AssertError(HttpStatusCode.Conflict, "Transmission response error - Check credentials");
        var card = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "transmission")).Body);

        Assert.False(card.GetProperty("ok").GetBoolean());
        Assert.Equal(HomepageCardFailure.Credentials, card.GetProperty("failure").GetString());
        Assert.Single(_app.Transmission.Requests);
    }

    [Theory]
    [InlineData("http://transmission.test:9091", "/transmission/rpc")]
    [InlineData("http://transmission.test:9091/torrents/", "/torrents/rpc")]
    [InlineData("http://transmission.test:9091/torrents/rpc", "/torrents/rpc")]
    public async Task Transmissions_rpc_path_follows_the_url(string url, string path)
    {
        _app.Transmission.RpcPath = path;
        using var http = new HttpClient(_app.Transmission, disposeHandler: false) { BaseAddress = IntegrationServer.Create(url)!.BaseUri };

        var sessions = new DownloaderSessions(TimeProvider.System);
        var queue = await new TransmissionClient(http).LoadAsync(sessions, "key", FakeTransmission.Username, FakeTransmission.Password, Cancel);

        Assert.Equal(DownloaderOutcome.Ok, queue.Outcome);
    }

    [Fact]
    public async Task Deluge_signs_in_once_signs_in_again_when_the_session_expires_and_hides_states_by_default()
    {
        await _app.SetUpAsync("deluge", new DelugeSettings { Url = FakeDeluge.BaseUrl, HideCompleted = true }, DelugeSettings.PasswordSecret, FakeDeluge.Password);
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "deluge")).Body);
        await DownloaderTestApp.DataAsync(user, "deluge");
        Assert.Equal(1, _app.Deluge.Logins);
        _app.Deluge.ExpireSessions();
        var compat = await CompatCalls.GetAsync(user, "/api/v2/homepage/deluge/queue");

        Assert.Equal(2, _app.Deluge.Logins);
        Assert.Equal(("2.0 MiB/s", "50 KiB/s"), (data.GetProperty("download").GetString(), data.GetProperty("upload").GetString()));
        var items = data.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Debian netinst", "Ubuntu desktop"], items.Select(i => i.GetProperty("name").GetString()));
        Assert.All(items, i => Assert.Equal(JsonValueKind.Null, i.GetProperty("state").ValueKind));
        Assert.Equal(45.6, items[0].GetProperty("percent").GetDouble());
        compat.AssertSuccess(null);
        var torrent = compat.Data.GetProperty("content").GetProperty("queueItems")[0];
        Assert.Equal("aaa111", torrent.GetProperty("hash").GetString());
        Assert.False(torrent.TryGetProperty("save_path", out _));
        Assert.DoesNotContain("synthetic-passkey", compat.Data.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("syntheticsession", compat.Data.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deluge_without_a_daemon_or_with_a_wrong_password_says_so()
    {
        await _app.SetUpAsync("deluge", new DelugeSettings { Url = FakeDeluge.BaseUrl }, DelugeSettings.PasswordSecret, FakeDeluge.Password);
        using var user = await _app.UserAsync();
        _app.Deluge.Connected = false;

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/deluge/queue")).AssertError(HttpStatusCode.Conflict, "Deluge is not connected to a daemon");
        Assert.Contains("isn't connected to a Deluge daemon",
            JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "deluge")).Body).GetProperty("problem").GetString(), StringComparison.Ordinal);
            Assert.Equal(HomepageCardFailure.Unavailable, JsonElement.Parse((await DownloaderTestApp.DataAsync(user, "deluge")).Body).GetProperty("failure").GetString());

        await using (var scope = _app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(DelugeSettings.PasswordSecret, "wrong-synthetic", Cancel);
        }

        (await CompatCalls.GetAsync(user, "/api/v2/homepage/deluge/queue")).AssertError(HttpStatusCode.Conflict, "Deluge response error - Check credentials");
    }

    [Fact]
    public async Task Junk_answers_are_unreadable_not_a_crash()
    {
        await _app.SetUpAsync("deluge", new DelugeSettings { Url = FakeDeluge.BaseUrl }, DelugeSettings.PasswordSecret, FakeDeluge.Password);
        await _app.SetUpAsync("transmission", TransmissionAt(), TransmissionSettings.PasswordSecret, FakeTransmission.Password);
        using var user = await _app.UserAsync();
        _app.Deluge.RawAnswer = """{"result":{"connected":true,"torrents":{"a":{"name":"x","name":"y"}}}}""";
        _app.Transmission.RawAnswer = "<html>not json</html>";

        Assert.Equal(HttpStatusCode.BadGateway, (await DownloaderTestApp.DataAsync(user, "deluge")).Status);
        (await CompatCalls.GetAsync(user, "/api/v2/homepage/transmission/queue")).AssertError(HttpStatusCode.InternalServerError, "Transmission response error - Check URL and credentials");
    }

    [Fact]
    public async Task A_stalled_body_is_cut_off_by_the_request_timeout()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(Cancel);
            var stream = connection.GetStream();
            if (await stream.ReadAsync(new byte[8192], Cancel) == 0)
            {
                return;
            }

            // Headers and part of the body, then nothing.
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{\"result\":"u8.ToArray(), Cancel);
            await Task.Delay(Timeout.Infinite, stop.Token).ContinueWith(_ => { }, TaskScheduler.Default);
        }, Cancel);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddIntegrationClient("deluge");
        services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = TimeSpan.FromSeconds(1));
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IntegrationClients>().Create<DelugeClient>("deluge", IntegrationServer.Create($"http://127.0.0.1:{port}")!);
        var sessions = new DownloaderSessions(TimeProvider.System);
        var started = TimeProvider.System.GetTimestamp();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.LoadAsync(sessions, "key", FakeDeluge.Password, Cancel));

        Assert.IsType<TaskCanceledException>(exception);
        Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await server;
    }

    [Fact]
    public async Task A_corrupt_compressed_body_is_a_failed_request()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(Cancel);
            var stream = connection.GetStream();
            if (await stream.ReadAsync(new byte[8192], Cancel) == 0)
            {
                return;
            }

            byte[] junk = [.. "not gzip at all"u8, 0xFF, 0x00, 0x13, 0x37];
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: gzip\r\nContent-Length: {junk.Length}\r\nConnection: close\r\n\r\n"), Cancel);
            await stream.WriteAsync(junk, Cancel);
        }, Cancel);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddIntegrationClient("sabnzbd");
        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IntegrationClients>()
            .Create<HomePort.Integrations.Sabnzbd.SabnzbdClient>("sabnzbd", IntegrationServer.Create($"http://127.0.0.1:{port}")!);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.LoadAsync("synthetic", Cancel));
        await server;
    }

    private static TransmissionSettings TransmissionAt(Action<TransmissionSettings>? change = null)
    {
        var settings = new TransmissionSettings { Url = FakeTransmission.BaseUrl, Username = FakeTransmission.Username };
        change?.Invoke(settings);
        return settings;
    }
}
