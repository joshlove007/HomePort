using System.Net;
using System.Net.WebSockets;
using System.Text;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>Gate tests that need their own HomePort: a real Kestrel server, the gate switched off, the admin changes.</summary>
public sealed class GateStandaloneTests
{
    private const string PublicUrl = "https://portal.example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WebSockets_pass_through_the_gate_for_allowed_users_only()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain)] };
        factory.UseKestrel(0);
        factory.StartServer();
        var user = await factory.AddUserAsync("ws-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await GateOnAsync(factory, new GatedApp { Host = "ws.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.User });
        var address = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = address };
        using var signIn = await http.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var session = SigninFixture.OverHttps(SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal)));
        var socketUrl = new UriBuilder(address) { Scheme = "ws", Path = "/ws" }.Uri;

        // The Host header picks the gated app.
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Host", "ws.example.com");
        socket.Options.SetRequestHeader("X-Forwarded-Proto", "https");
        socket.Options.SetRequestHeader("Cookie", session);
        await socket.ConnectAsync(socketUrl, Cancel);
        await socket.SendAsync(Encoding.UTF8.GetBytes("hello gate"), WebSocketMessageType.Text, endOfMessage: true, Cancel);
        var buffer = new byte[100];
        var received = await socket.ReceiveAsync(buffer, Cancel);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Cancel);

        using var guest = new ClientWebSocket();
        guest.Options.SetRequestHeader("Host", "ws.example.com");
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => guest.ConnectAsync(socketUrl, Cancel));

        Assert.Equal("hello gate", Encoding.UTF8.GetString(buffer, 0, received.Count));
        Assert.Contains("401", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Uploads_larger_than_kestrels_default_limit_stream_through()
    {
        const long size = 40L * 1024 * 1024;
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain)] };
        factory.UseKestrel(0);
        factory.StartServer();
        var user = await factory.AddUserAsync("up-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await GateOnAsync(factory, new GatedApp { Host = "upload.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.User });
        var address = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = address, Timeout = TimeSpan.FromMinutes(2) };
        using var signIn = await http.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var session = SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal));

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/upload", UriKind.Relative)) { Content = new ZeroContent(size) };
        request.Headers.Host = "upload.example.com";
        request.Headers.Add("Cookie", session);
        using var response = await http.SendAsync(request, Cancel);
        var body = System.Text.Json.JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(size, body.GetProperty("bytes").GetInt64());
    }

    [Fact]
    public async Task An_upload_reaches_the_app_while_the_browser_is_still_sending_it()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain)] };
        factory.UseKestrel(0);
        factory.StartServer();
        var user = await factory.AddUserAsync("st-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.User);
        await GateOnAsync(factory, new GatedApp { Host = "stream.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.User });
        var address = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = address, Timeout = TimeSpan.FromMinutes(5) };
        using var signIn = await http.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Cancel);
        var session = SigninFixture.SetCookies(signIn).Select(c => c.Split(';')[0]).Single(c => c.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal));

        // The second half is only sent once the app has the first: if anything on the way held the body back until it
        // was complete (buffering it), the app would never see a byte and this would time out.
        var started = backend.NextUploadStarted();
        var content = new SignalledContent(started, half: 256 * 1024);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/upload", UriKind.Relative)) { Content = content };
        request.Headers.Host = "stream.example.com";
        request.Headers.Add("Cookie", session);
        using var response = await http.SendAsync(request, Cancel).WaitAsync(TimeSpan.FromMinutes(3), Cancel);
        var body = System.Text.Json.JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

        Assert.True(content.WaitedForTheApp);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2 * 256 * 1024, body.GetProperty("bytes").GetInt64());
    }

    /// <summary>
    /// Opt-in throughput check (<c>HOMEPORT_BENCH=1</c>): 1 GB uploads with a Content-Length, as browsers send them,
    /// straight to the app and through the gate over loopback, best of three in MB/s. Not a pass/fail number; it shows
    /// what the gate costs on this machine.
    /// </summary>
    [Fact]
    public async Task Upload_throughput_straight_and_through_the_gate()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HOMEPORT_BENCH") == "1", "Set HOMEPORT_BENCH=1 to measure upload throughput.");
        const long size = 1024L * 1024 * 1024;
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        factory.UseKestrel(0);
        factory.StartServer();
        await GateOnAsync(factory, new GatedApp { Host = "bench.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Open });
        var address = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) };

        async Task<double> MeasureAsync(Uri url, string? host)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ZeroContent(size, knownLength: true) };
            if (host is not null)
            {
                request.Headers.Host = host;
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await http.SendAsync(request, Cancel);
            response.EnsureSuccessStatusCode();
            return size / 1024d / 1024d / watch.Elapsed.TotalSeconds;
        }

        // Best of three, alternating, so a busy machine skews both sides alike.
        double straight = 0, gated = 0;
        for (var i = 0; i < 3; i++)
        {
            straight = Math.Max(straight, await MeasureAsync(new Uri(new Uri(backend.Url), "/upload"), null));
            gated = Math.Max(gated, await MeasureAsync(new Uri(address, "/upload"), "bench.example.com"));
        }

        TestContext.Current.SendDiagnosticMessage($"Upload: straight {straight:F0} MB/s, through the gate {gated:F0} MB/s");
        Console.WriteLine($"BENCH upload: straight {straight:F0} MB/s, through the gate {gated:F0} MB/s");
    }

    [Fact]
    public async Task An_app_with_an_upload_limit_refuses_bigger_bodies_with_413()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        factory.UseKestrel(0);
        factory.StartServer();
        await GateOnAsync(factory, new GatedApp { Host = "small.example.com", BackendUrl = backend.Url, AllowLocalBackend = true, Mode = GateMode.Open, MaxRequestBodyMegabytes = 1 });
        var address = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = address };
        using var small = new HttpRequestMessage(HttpMethod.Post, new Uri("/upload", UriKind.Relative)) { Content = new ZeroContent(512 * 1024, knownLength: true) };
        small.Headers.Host = "small.example.com";
        using var allowed = await http.SendAsync(small, Cancel);

        // The refused uploads are sent by hand. HttpClient sends the whole body before it reads the answer, and Kestrel
        // closes the connection after a 413, so on a busy machine the client could get a reset instead of the answer.
        // Here nothing is sent after the bytes that make the gate refuse, so the answer always arrives.
        // A length over the limit is refused before any of the body is sent.
        var announced = await PostByHandAsync(address, "small.example.com", "Content-Length: 2097152", []);

        // Kestrel counts a chunked body's framing toward the limit: a 7-byte chunk header ("FFFFA\r\n") and 0xFFFFA bytes
        // come to exactly one byte over 1 MB, and the body ends there, unfinished.
        var chunked = await PostByHandAsync(address, "small.example.com", "Transfer-Encoding: chunked", [.. "FFFFA\r\n"u8, .. new byte[0xFFFFA]]);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, announced);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked);
    }

    /// <summary>Writes a POST to <c>/upload</c> straight onto a connection, with one extra header and the raw body bytes, and returns the answer's status.</summary>
    private static async Task<HttpStatusCode> PostByHandAsync(Uri address, string host, string header, byte[] body)
    {
        using var connection = new System.Net.Sockets.TcpClient();
        await connection.ConnectAsync(address.Host, address.Port, Cancel);
        var stream = connection.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"POST /upload HTTP/1.1\r\nHost: {host}\r\n{header}\r\n\r\n"), Cancel);
        await stream.WriteAsync(body, Cancel);

        // "HTTP/1.1 413 Payload Too Large". The time limit only turns a hang into a failure.
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync(Cancel).AsTask().WaitAsync(TimeSpan.FromMinutes(1), Cancel);
        return (HttpStatusCode)int.Parse(statusLine!.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Sends <c>half</c> bytes, waits for <c>appHasIt</c>, then the other half. The wait's limit only turns a hang into a
    /// failure: how soon the app gets the first half depends on how busy the machine is.
    /// </summary>
    private sealed class SignalledContent(Task appHasIt, int half) : HttpContent
    {
        public bool WaitedForTheApp { get; private set; }

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var chunk = new byte[half];
            await stream.WriteAsync(chunk);
            await stream.FlushAsync();
            await appHasIt.WaitAsync(TimeSpan.FromMinutes(2));
            WaitedForTheApp = true;
            await stream.WriteAsync(chunk);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 2L * half;
            return true;
        }
    }

    /// <summary>A request body of zeros written in chunks as it is sent, never held in memory, with no length up front.</summary>
    private sealed class ZeroContent(long size, bool knownLength = false) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var chunk = new byte[64 * 1024];
            for (var sent = 0L; sent < size; sent += chunk.Length)
            {
                await stream.WriteAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, size - sent)));
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = knownLength ? size : 0;
            return knownLength;
        }
    }

    [Fact]
    public async Task The_gate_is_off_by_default_and_needs_a_public_url()
    {
        await using var backend = await GateBackend.StartAsync();
        using var withUrl = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        using var withoutUrl = new HomePortFactory();
        var app = new GatedApp { Host = "sonarr.example.com", BackendUrl = backend.Url, AllowLocalBackend = true };
        await withUrl.UpdateAsync(async db =>
        {
            db.GatedApps.Add(app);
            await db.SaveChangesAsync(Cancel);
        });
        await withUrl.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        await GateOnAsync(withoutUrl, new GatedApp { Host = "sonarr.example.com", BackendUrl = backend.Url, AllowLocalBackend = true });

        using var off = await GetAsync(withUrl, "sonarr.example.com", "/healthz");
        using var noUrl = await GetAsync(withoutUrl, "sonarr.example.com", "/healthz");

        Assert.Equal("Healthy", await off.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("Healthy", await noUrl.Content.ReadAsStringAsync(Cancel));
        Assert.False(withUrl.Services.GetRequiredService<GateConfig>().Enabled);
        Assert.False(withoutUrl.Services.GetRequiredService<GateConfig>().Enabled);
    }

    [Fact]
    public async Task A_new_app_lets_anyone_signed_in_through_the_host_cookie_handshake()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl), (SharedCookie.Setting, SharedCookie.Domain)] };
        var admin = await factory.AddUserAsync("new-app-admin", GroupLevels.Admin);
        var user = await factory.AddUserAsync("new-app-user", GroupLevels.User);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        var form = new GateAppForm { Host = "new.example.com", BackendUrl = backend.Url, AllowLocalBackend = true };

        Assert.Null(await RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done)));
        Assert.Null(await RunAsync(factory, db => GateAdmin.SaveSettingsAsync(db, caller, TimeProvider.System, options, true, null, Confirmed.Done)));
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);

        // HomePort's session cookie stays on its own host, so the app's host signs people in with the handshake rather
        // than sending them round between the app and the sign-in page.
        var app = await QueryAsync(factory, db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == "new.example.com", Cancel));
        Assert.Equal((GroupLevels.AnySignedIn, true), (app.MinGroupId, app.HostOnlyCookie));
        using var client = await factory.SignedInClientAsync(user);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/", UriKind.Relative));
        request.Headers.Host = "new.example.com";
        request.Headers.TryAddWithoutValidation("Accept", "text/html");
        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith(PublicUrl + GateHandshake.PortalPath, response.Headers.Location?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Homeports_own_host_is_never_proxied_even_if_the_table_says_so()
    {
        await using var backend = await GateBackend.StartAsync();
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        await GateOnAsync(factory, new GatedApp { Host = "portal.example.com", BackendUrl = backend.Url, AllowLocalBackend = true });

        using var response = await GetAsync(factory, "portal.example.com", "/healthz");

        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task Only_an_admin_changes_the_gate_and_every_change_is_audited()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("gate-admin", GroupLevels.Admin);
        var listed = await factory.AddUserAsync("gate-listed", GroupLevels.User);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var coAdmin = caller with { GroupId = GroupLevels.CoAdmin };
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        GateAppForm Form(Action<GateAppForm>? change = null)
        {
            var form = new GateAppForm { Host = "Sonarr.Example.com.", BackendUrl = "http://192.168.1.10:8989" };
            change?.Invoke(form);
            return form;
        }

        Task<AdminError?> Save(CurrentUser who, GateAppForm form) => RunAsync(factory, db => GateAdmin.SaveAppAsync(db, who, TimeProvider.System, options, form, Confirmed.Done));

        Assert.Equal(AdminError.NotAuthorized, await Save(coAdmin, Form()));
        Assert.Equal(AdminError.NotAuthorized, await RunAsync(factory, db => GateAdmin.SaveSettingsAsync(db, coAdmin, TimeProvider.System, options, true, null, Confirmed.Done)));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await RunAsync(factory, db => GateAdmin.SaveSettingsAsync(db, caller, TimeProvider.System, new HomePortOptions(), true, null, Confirmed.Done)))?.Status);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await RunAsync(factory, db => GateAdmin.SaveSettingsAsync(db, caller, TimeProvider.System, options, true, "0.0.0.0/0", Confirmed.Done)))?.Status);
        foreach (var invalid in new Action<GateAppForm>[]
                 {
                     f => f.Host = "https://sonarr.example.com",
                     f => f.Host = "*.example.com",
                     f => f.Host = "portal.example.com",
                     f => f.BackendUrl = "ftp://192.168.1.10/",
                     f => f.BackendUrl = "http://user:secret@192.168.1.10/",
                     f => f.BackendUrl = "http://192.168.1.10/?x=1",
                     f => f.BackendUrl = "http://127.0.0.1:8989",
                     f => f.BackendUrl = "http://localhost:8989",
                     f => f.BackendUrl = "http://169.254.169.254/",
                     f => f.BackendUrl = "http://[::1]:8989/",
                     f => f.BackendUrl = "http://sonarr.example.com:8989",
                     f => f.MinGroupId = GroupLevels.Guest,
                     f => f.AllowedUserIds = [int.MaxValue],
                     f => f.AllowedUserIds = [.. Enumerable.Range(1, GateRules.MaxAllowed + 1)],
                     f => f.AllowedGroupIds = [77],
                     f => f.LanCidrs = "not-a-network",
                     f => f.PathPrefixes = "admin",
                     f => f.PathPrefixes = "/a/../b",
                     f => f.Mode = GateMode.Paths,
                 })
        {
            Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await Save(caller, Form(invalid)))?.Status);
        }

        Assert.Null(await Save(caller, Form(f => (f.AllowedUserIds, f.AllowedGroupIds, f.Mode, f.PathPrefixes) = (new[] { listed.Id, listed.Id }, new[] { GroupLevels.PowerUser }, GateMode.Paths, "/admin/, /Settings"))));
        Assert.Null(await Save(caller, Form(f => (f.Host, f.BackendUrl, f.AllowLocalBackend) = ("local.example.com", "http://127.0.0.1:8989", true))));
        Assert.Equal(StatusCodes.Status409Conflict, (await Save(caller, Form(f => f.Host = "SONARR.example.com")))?.Status);
        var saved = await QueryAsync(factory, db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == "sonarr.example.com", Cancel));
        Assert.Equal([listed.Id], saved.AllowedUserIds);
        Assert.Equal([GroupLevels.PowerUser], saved.AllowedGroupIds);
        Assert.Equal(["/admin", "/Settings"], saved.PathPrefixes);
        Assert.Equal("http://192.168.1.10:8989/", saved.BackendUrl);

        Assert.Null(await Save(caller, Form(f => (f.Id, f.Maintenance, f.Mode, f.PathPrefixes) = (saved.Id, true, GateMode.Paths, "/admin"))));
        Assert.Null(await RunAsync(factory, db => GateAdmin.SaveSettingsAsync(db, caller, TimeProvider.System, options, true, "192.168.0.0/24", Confirmed.Done)));
        Assert.Equal(AdminError.NotAuthorized, await RunAsync(factory, db => GateAdmin.DeleteAppAsync(db, coAdmin, TimeProvider.System, saved.Id)));
        Assert.Null(await RunAsync(factory, db => GateAdmin.DeleteAppAsync(db, caller, TimeProvider.System, saved.Id)));

        var audit = await QueryAsync(factory, db => db.AuditLog.AsNoTracking().Where(a => a.Action.StartsWith("gate.")).OrderBy(a => a.Id).Select(a => new { a.Action, a.Detail }).ToListAsync(Cancel));
        // The first app only asks for sign-in on some paths, so it was made public; dropping /Settings later opens that path too.
        Assert.Equal(["gate.app.create", GateAdmin.PublicAction, "gate.app.create", "gate.app.update", GateAdmin.PublicPathsAction, "gate.proxy", "gate.app.delete"], audit.Select(a => a.Action));
        Assert.EndsWith("1 path made public, open without signing in to HomePort: /Settings", audit[4].Detail, StringComparison.Ordinal);
        Assert.Contains("Maintenance", audit[3].Detail, StringComparison.Ordinal);
        Assert.Contains("PathPrefixes", audit[3].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("BackendUrl", audit[3].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lan_lists_that_cover_too_much_are_refused_but_ones_saved_before_keep_working_with_a_warning()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("lan-wide-admin", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        Task<AdminError?> SaveLan(bool on, string lan) => RunAsync(factory, db => GateAdmin.SaveSettingsAsync(db, caller, TimeProvider.System, options, on, lan, Confirmed.Done));
        Task<AdminError?> Save(GateAppForm form) => RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done));

        var refused = await SaveLan(true, "192.168.0.0/24, 0.0.0.0/1");
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, refused?.Status);
        Assert.Contains("LAN lists are for your own networks", refused!.Message, StringComparison.Ordinal);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity,
            (await Save(new GateAppForm { Host = "wide.example.com", BackendUrl = "http://192.168.1.10/", Mode = GateMode.Lan, LanCidrs = "8.0.0.0/12" }))?.Status);
        var import = await QueryAsync(factory, async db => (await GateImport.ImportAsync(db, caller, TimeProvider.System, options,
            """{ "format": "homeport-gate/1", "lanNetworks": ["1.0.0.0/8"], "apps": [] }""", Confirmed.Done)).Plan.Errors);
        Assert.StartsWith("lanNetworks: 1.0.0.0/8 is a public network wider than /16", Assert.Single(import), StringComparison.Ordinal);

        // Saved before the rule: the gate still loads them, and the page warns.
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            var gate = await settings.GetAsync<GateSettings>(GateSettings.Section);
            gate.LanNetworks = ["192.168.0.0/24", "0.0.0.0/1"];
            await settings.SaveAsync(GateSettings.Section, gate);
            db.GatedApps.Add(new GatedApp { Host = "old.example.com", BackendUrl = "http://192.168.1.11/", Mode = GateMode.Lan, LanCidrs = ["8.0.0.0/12"] });
            await db.SaveChangesAsync(Cancel);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        var saved = await QueryAsync(factory, db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == "old.example.com", Cancel));
        Assert.Contains("0.0.0.0/1", GateAdmin.LanWarning("The gate's", ["192.168.0.0/24", "0.0.0.0/1"]), StringComparison.Ordinal);
        Assert.StartsWith("old.example.com's LAN networks include 8.0.0.0/12,", GateAdmin.LanWarning("old.example.com's", saved.LanCidrs), StringComparison.Ordinal);
        Assert.Null(GateAdmin.LanWarning("The gate's", ["192.168.0.0/24"]));

        // Other changes still save next to them; a new entry like them doesn't.
        Assert.Null(await SaveLan(false, "192.168.0.0/24, 0.0.0.0/1"));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await SaveLan(false, "192.168.0.0/24, 0.0.0.0/1, 128.0.0.0/1"))?.Status);
        var form = GateAdmin.ToForm(saved, new HashSet<int>(), new HashSet<int>());
        form.Maintenance = true;
        Assert.Null(await Save(form));
        form.LanCidrs = "8.0.0.0/12, 16.0.0.0/12";
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, (await Save(form))?.Status);
    }

    [Fact]
    public async Task Allowed_users_and_groups_round_trip_by_id_whatever_their_names_look_like()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        var admin = await factory.AddUserAsync("gate-ids-admin", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, null);
        var options = factory.Services.GetRequiredService<HomePortOptions>();
        // Names that a text list would split, trim or read as an id.
        var spaced = await factory.AddUserAsync("Jane Doe", GroupLevels.User);
        var comma = await factory.AddUserAsync("smith, john", GroupLevels.User);
        var hash = await factory.AddUserAsync($"#{admin.Id}", GroupLevels.User);
        var gone = await factory.AddUserAsync("gone-later", GroupLevels.User);
        var form = new GateAppForm
        {
            Host = "ids.example.com",
            BackendUrl = "http://192.168.1.10:8989",
            AllowedUserIds = [spaced.Id, comma.Id, hash.Id, gone.Id],
            AllowedGroupIds = [GroupLevels.PowerUser, GroupLevels.Guest],
        };

        Assert.Null(await RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, form, Confirmed.Done)));
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == gone.Id).ExecuteDeleteAsync(Cancel));
        var stored = await QueryAsync(factory, db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Host == "ids.example.com", Cancel));
        var (userIds, groupIds) = await QueryAsync(factory, async db =>
            ((await db.Users.Select(u => u.Id).ToListAsync(Cancel)).ToHashSet(), (await db.Groups.Select(g => g.Id).ToListAsync(Cancel)).ToHashSet()));
        var edited = GateAdmin.ToForm(stored, userIds, groupIds);
        Assert.Null(await RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, edited, Confirmed.Done)));
        var again = GateAdmin.ToForm(await QueryAsync(factory, db => db.GatedApps.AsNoTracking().SingleAsync(a => a.Id == stored.Id, Cancel)), userIds, groupIds);
        Assert.Null(await RunAsync(factory, db => GateAdmin.SaveAppAsync(db, caller, TimeProvider.System, options, again, Confirmed.Done)));
        var lastAudit = await QueryAsync(factory, db => db.AuditLog.AsNoTracking().OrderBy(a => a.Id).Select(a => a.Detail).LastAsync(Cancel));

        Assert.Equal([spaced.Id, comma.Id, hash.Id, gone.Id], stored.AllowedUserIds);
        Assert.Equal([spaced.Id, comma.Id, hash.Id], edited.AllowedUserIds);
        Assert.Equal([GroupLevels.PowerUser, GroupLevels.Guest], edited.AllowedGroupIds);
        Assert.Equal(edited.AllowedUserIds, again.AllowedUserIds);
        Assert.Equal(edited.AllowedGroupIds, again.AllowedGroupIds);
        Assert.DoesNotContain("Allowed", lastAudit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_page_warns_about_host_only_cookie_apps_on_another_site_and_names_their_iframe_tabs()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.AddRange(
                new GatedApp { Host = "media.other-site.net", BackendUrl = "http://192.168.1.10/", HostOnlyCookie = true },
                new GatedApp { Host = "sonarr.example.com", BackendUrl = "http://192.168.1.11/", HostOnlyCookie = true });
            db.Tabs.Add(new Tab { Name = "Media frame", Url = "https://media.other-site.net/web", Type = TabType.Iframe, Enabled = true });
            await db.SaveChangesAsync(Cancel);
        });
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("gate-warn-admin", GroupLevels.Admin));

        using var page = await admin.GetAsync(new Uri("/admin/gate", UriKind.Relative), Cancel);
        var html = await page.Content.ReadAsStringAsync(Cancel);

        Assert.Contains("media.other-site.net is on a different site than HomePort", html, StringComparison.Ordinal);
        Assert.Contains("Media frame", html, StringComparison.Ordinal);
        Assert.DoesNotContain("sonarr.example.com is on a different site", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_admin_page_is_for_admins_and_co_admins()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", PublicUrl)] };
        using var coAdmin = await factory.SignedInClientAsync(await factory.AddUserAsync("gate-page-co", GroupLevels.CoAdmin));
        using var user = await factory.SignedInClientAsync(await factory.AddUserAsync("gate-page-user", GroupLevels.User));

        using var allowed = await coAdmin.GetAsync(new Uri("/admin/gate", UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri("/admin/gate", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains("Built-in gate", await allowed.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    private static async Task GateOnAsync(HomePortFactory factory, GatedApp app)
    {
        await factory.UpdateAsync(async db =>
        {
            var settings = new SettingsStore(db, TimeProvider.System);
            await settings.SaveAsync(GateSettings.Section, new GateSettings { ProxyEnabled = true }, Cancel);
            db.GatedApps.Add(app);
            await db.SaveChangesAsync(Cancel);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
    }

    private static async Task<HttpResponseMessage> GetAsync(HomePortFactory factory, string host, string path)
    {
        using var client = factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        return await client.SendAsync(request, Cancel);
    }

    private static async Task<AdminError?> RunAsync(HomePortFactory factory, Func<HomePortDb, Task<AdminError?>> change)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        return await AdminWrite.RunAsync(db, () => change(db), Cancel);
    }

    private static async Task<T> QueryAsync<T>(HomePortFactory factory, Func<HomePortDb, Task<T>> query)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }
}

public sealed class GateRulesTests
{
    private static readonly IReadOnlyList<IPNetwork> Trusted = [IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12")];

    [Theory]
    [InlineData("/", false)]
    [InlineData("/public/admin", false)]
    [InlineData("/administrator", false)]
    [InlineData("/admin", true)]
    [InlineData("/Admin/x", true)]
    [InlineData("/admin/", true)]
    [InlineData("//admin", true)]
    [InlineData("/admin%2Fx", true)]
    [InlineData("/x/..", true)]
    [InlineData("/admin\\x", true)]
    [InlineData("/admin;a=b", true)]
    [InlineData("/admin. ", true)]
    [InlineData("/a\tb", true)]
    [InlineData("/a%09b", true)]
    [InlineData("/settings/a", true)]
    public void Path_prefixes_match_whole_segments_and_anything_ambiguous_is_protected(string path, bool expected) =>
        Assert.Equal(expected, GateRules.IsProtectedPath(new PathString(path), ["/admin", "/settings/"]));

    [Theory]
    [InlineData("Remote_User", true)]
    [InlineData("X_Forwarded_User", true)]
    [InlineData("HTTP_REMOTE_USER", true)]
    [InlineData("Some_App_Header", true)]
    [InlineData("Remote-User", true)]
    [InlineData("x-auth-request-email", true)]
    [InlineData("X-Api-Key", false)]
    [InlineData("Authorization", false)]
    public void Identity_headers_and_any_name_with_an_underscore_never_reach_the_app(string name, bool dropped) =>
        Assert.Equal(dropped, GateTransforms.IsDropped(name));

    [Theory]
    [InlineData("https://portal.example.com", "__Host-homeport_gate")]
    [InlineData("http://portal.example.com", "homeport_gate")]
    public void The_gates_cookies_use_the_host_prefix_when_homeport_is_https(string publicUrl, string expected)
    {
        var services = new ServiceCollection().AddSingleton(new HomePortOptions { PublicUrl = publicUrl }).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };

        Assert.Equal(expected, GateHandshake.CookieName(http, GateHandshake.HostCookie));
    }

    [Theory]
    [InlineData("__Host-homeport_gate=v", "v")]
    [InlineData("a=1; __Host-homeport_gate=v; b=2", "v")]
    [InlineData("__HOST-homeport_gate=v", null)]
    [InlineData("__Host-homeport_gate=v; __HOST-homeport_gate=w", null)]
    [InlineData("__host-homeport_gate=w; __Host-homeport_gate=v", null)]
    [InlineData("__Host-homeport_gate=v; __Host-homeport_gate=v", null)]
    [InlineData("homeport_gate=v", null)]
    [InlineData("", null)]
    public void Gate_cookies_match_exactly_and_ambiguous_ones_count_as_absent(string cookieHeader, string? expected)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = cookieHeader;

        Assert.Equal(expected, GateHandshake.ReadCookie(http, "__Host-homeport_gate"));
    }

    [Fact]
    public void Homeports_credential_cookies_are_dropped_whatever_their_case_and_app_cookies_are_untouched()
    {
        string[] headers =
        [
            "HOMEPORT_SESSION=a; Organizr_Token_x=b; __HOST-homeport_gate=c; Homeport_Gate_State=d; __host-HOMEPORT_GATE_STATE=e",
            ".ASPNETCORE.ANTIFORGERY.ABC=f; App=1; Connect.SID=2; JELLYFIN_credentials=3; MPT=4; homeport_theme=5",
        ];

        Assert.Equal("App=1; Connect.SID=2; JELLYFIN_credentials=3; MPT=4; homeport_theme=5",
            GateTransforms.KeptCookies(headers, passCompatCookie: false, ".AspNetCore.Antiforgery.abc"));
        Assert.Equal("Organizr_Token_x=b; App=1; Connect.SID=2; JELLYFIN_credentials=3; MPT=4; homeport_theme=5",
            GateTransforms.KeptCookies(headers, passCompatCookie: true, ".AspNetCore.Antiforgery.abc"));
    }

    [Theory]
    [InlineData("homeport_sessionC1", "homeport_session")]
    [InlineData("HOMEPORT_SESSIONc12", "HOMEPORT_SESSION")]
    [InlineData(".AspNetCore.Antiforgery.abcC3", ".AspNetCore.Antiforgery.abc")]
    [InlineData("homeport_session", "homeport_session")]
    [InlineData("homeport_sessionC", "homeport_sessionC")]
    [InlineData("C1", "C1")]
    [InlineData("app2", "app2")]
    public void Chunk_cookies_name_the_cookie_they_belong_to(string name, string expected) =>
        Assert.Equal(expected, GateTransforms.ChunkBase(name));

    [Fact]
    public void Chunks_of_homeports_credential_cookies_are_dropped_and_app_chunks_kept() =>
        Assert.Equal("AppC1=1; homeport_themeC1=2",
            GateTransforms.KeptCookies(
                ["homeport_session=chunks-2; homeport_sessionC1=a; Homeport_SessionC2=b; AppC1=1",
                 ".AspNetCore.Antiforgery.abcC1=c; organizr_token_xC1=d; __Host-homeport_gateC1=e; homeport_themeC1=2"],
                passCompatCookie: false, ".AspNetCore.Antiforgery.abc"));

    [Fact]
    public void The_host_only_session_cookie_and_its_chunks_are_dropped_both_ways()
    {
        IHeaderDictionary headers = new HeaderDictionary();
        headers.SetCookie = new Microsoft.Extensions.Primitives.StringValues(["__Host-homeport_session=a; Path=/; Secure", "__HOST-HOMEPORT_SESSIONc1=b", "app=1"]);

        Assert.Equal("app=2",
            GateTransforms.KeptCookies(["__Host-homeport_session=chunks-2; __Host-homeport_sessionC1=a; __host-HOMEPORT_SESSIONc2=b; app=2"], passCompatCookie: true, null));
        Assert.Equal(["session", "session"], GateTransforms.DropCredentialSetCookies(headers, null));
        Assert.Equal(["app=1"], headers.SetCookie.ToArray());
    }

    [Theory]
    [InlineData("sonarr.example.com", "a.b.example.com", true)]
    [InlineData("example.com", "NAS.Example.COM.", true)]
    [InlineData("nas.example.co.uk", "other.co.uk", false)]
    [InlineData("example-nas.synology.me", "example-portal.synology.me", false)]
    [InlineData("192.168.1.10", "192.168.1.11", false)]
    [InlineData("localhost", "localhost", true)]
    public void Two_gate_hosts_are_one_site_when_browsers_say_so(string host, string other, bool same) =>
        Assert.Equal(same, GateRules.IsSameSite(host, other));

    [Fact]
    public void Host_only_cookie_apps_on_another_site_get_a_warning_naming_their_iframe_tabs()
    {
        Tab[] tabs =
        [
            new() { Name = "Framed", Url = "https://media.other.net/web", Type = TabType.Iframe },
            new() { Name = "Local framed", Url = "/relative", LocalUrl = "http://media.other.net:8096/", Type = TabType.Iframe },
            new() { Name = "Window", Url = "https://media.other.net/", Type = TabType.NewWindow },
            new() { Name = "Elsewhere", Url = "https://elsewhere.other.net/", Type = TabType.Iframe },
        ];

        var warning = GateAdmin.CrossSiteWarning("media.other.net", hostOnlyCookie: true, "portal.example.com", tabs);

        Assert.NotNull(warning);
        Assert.Contains("Framed, Local framed.", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("Window", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("Elsewhere", warning, StringComparison.Ordinal);
        Assert.EndsWith("own window, not inside a HomePort tab.", GateAdmin.CrossSiteWarning("media.other.net", true, "portal.example.com", [])!, StringComparison.Ordinal);
        Assert.Null(GateAdmin.CrossSiteWarning("media.other.net", hostOnlyCookie: false, "portal.example.com", tabs));
        Assert.Null(GateAdmin.CrossSiteWarning("media.example.com", hostOnlyCookie: true, "portal.example.com", tabs));
        Assert.Null(GateAdmin.CrossSiteWarning("media.other.net", hostOnlyCookie: true, null, tabs));
    }

    [Fact]
    public void A_slash_prefix_protects_everything() =>
        Assert.True(GateRules.IsProtectedPath(new PathString("/anything"), ["/"]));

    [Fact]
    public void A_trusted_proxy_listed_in_ipv4_mapped_form_is_never_the_lan()
    {
        IReadOnlyList<IPNetwork> lan = [IPNetwork.Parse("192.168.0.0/24")];
        IReadOnlyList<IPNetwork> mappedProxy = [IPNetwork.Parse("::ffff:192.168.0.1/128")];

        Assert.False(GateRules.IsLan(IPAddress.Parse("::ffff:192.168.0.1"), lan, mappedProxy));
        Assert.True(GateRules.IsLan(IPAddress.Parse("::ffff:192.168.0.10"), lan, mappedProxy));
        Assert.True(GateRules.IsLan(IPAddress.Parse("192.168.0.10"), lan, mappedProxy));
    }

    [Fact]
    public void Host_only_cookie_apps_with_a_port_in_the_host_get_a_warning()
    {
        Assert.Contains("the port that HomePort's public address and \"Where your apps are reached\" give them", GateAdmin.PortWarning("media.example.com:8443", hostOnlyCookie: true), StringComparison.Ordinal);
        Assert.Null(GateAdmin.PortWarning("media.example.com", hostOnlyCookie: true));
        Assert.Null(GateAdmin.PortWarning("media.example.com:8443", hostOnlyCookie: false));
    }

    [Fact]
    public void Lan_addresses_count_but_never_a_trusted_proxys_own()
    {
        IReadOnlyList<IPNetwork> lan = [IPNetwork.Parse("192.168.0.0/24"), IPNetwork.Parse("172.17.0.0/16")];

        Assert.True(GateRules.IsLan(IPAddress.Parse("192.168.0.10"), lan, Trusted));
        Assert.True(GateRules.IsLan(IPAddress.Parse("::ffff:192.168.0.10"), lan, Trusted));
        Assert.False(GateRules.IsLan(IPAddress.Parse("172.17.0.1"), lan, Trusted));
        Assert.False(GateRules.IsLan(IPAddress.Parse("192.168.1.10"), lan, Trusted));
        Assert.False(GateRules.IsLan(null, lan, Trusted));
        Assert.False(GateRules.IsLan(IPAddress.Parse("192.168.0.10"), [], Trusted));
    }

    [Fact]
    public void Only_named_cookies_reach_an_app_that_lists_them_and_homeports_own_never_do()
    {
        string[] headers =
        [
            "homeport_session=a; organizr_token_x=b; SonarrAuth=1; sonarrauth=2; app_a=3; app=4",
            "connect.sid=5; jellyfin_credentials=6; homeport_sso_jellyfin=7; mpt=8",
        ];
        IReadOnlyList<string> named = ["SonarrAuth", "app_*", "homeport_session"];

        Assert.Equal("SonarrAuth=1; app_a=3", GateTransforms.KeptCookies(headers, passCompatCookie: false, null, named));
        // The Organizr cookie has its own switch, which a list doesn't need to repeat.
        Assert.Equal("organizr_token_x=b; SonarrAuth=1; app_a=3", GateTransforms.KeptCookies(headers, passCompatCookie: true, null, named));
        Assert.Equal("", GateTransforms.KeptCookies(headers, passCompatCookie: false, null, []));
        // Jellyfin's gate hand-off is HomePort's, so even "all cookies" leaves it out.
        Assert.DoesNotContain("homeport_sso_jellyfin", GateTransforms.KeptCookies(headers, passCompatCookie: false, null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SonarrAuth, connect.sid\napp_*", null)]
    [InlineData("*", "Not a cookie name: *.")]
    [InlineData("a b=c", "Not a cookie name: b=c.")]
    [InlineData("Homeport_Session", "Homeport_Session is one of HomePort's own cookies")]
    [InlineData("organizr_token_abc", "organizr_token_abc is one of HomePort's own cookies")]
    public void Cookie_allow_lists_take_cookie_names_and_prefixes_but_not_homeports_own(string text, string? problem)
    {
        var (names, error) = GateCookiePolicy.Parse(text);

        if (problem is null)
        {
            Assert.Null(error);
            Assert.Equal(["SonarrAuth", "connect.sid", "app_*"], names);
        }
        else
        {
            Assert.StartsWith(problem, error, StringComparison.Ordinal);
        }

        Assert.NotNull(GateCookiePolicy.Parse(string.Join(' ', Enumerable.Range(0, GateCookiePolicy.MaxNames + 1).Select(i => $"c{i}"))).Problem);
    }

    [Fact]
    public void Validators_carry_a_tag_of_the_framing_settings_and_lose_it_on_the_way_in()
    {
        var allow = GateValidators.Tag(GateFraming.AllowHomePort, "https://portal.example.com", [])!;
        Assert.Null(GateValidators.Tag(GateFraming.AppDecides, "https://portal.example.com", []));
        Assert.Null(GateValidators.Tag(GateFraming.AllowHomePort, null, []));
        Assert.NotEqual(allow, GateValidators.Tag(GateFraming.OnlyHomePort, "https://portal.example.com", []));
        Assert.NotEqual(allow, GateValidators.Tag(GateFraming.AllowHomePort, "https://portal.example.com", ["https://dash.example.com"]));
        Assert.Equal(allow, GateValidators.Tag(GateFraming.AllowHomePort, "https://portal.example.com", []));

        IHeaderDictionary response = new HeaderDictionary { ["ETag"] = "W/\"a,b\"", ["Last-Modified"] = "Sat, 19 Dec 2026 01:00:00 GMT" };
        GateValidators.TagResponse(response, allow);
        Assert.Equal($"W/\"a,b-hpf{allow}\"", response.ETag.ToString());
        Assert.False(response.ContainsKey("Last-Modified"));

        var unreadable = new HeaderDictionary { ["ETag"] = "abc" };
        GateValidators.TagResponse(unreadable, allow);
        Assert.False(unreadable.ContainsKey("ETag"));

        Assert.Equal(["\"a\"", "W/\"b,c\"", "*"], GateValidators.Parse(" \"a\" ,W/\"b,c\", *"));
        Assert.Null(GateValidators.Parse("\"a\" b"));
        Assert.Null(GateValidators.Parse("\"a"));
    }

    [Theory]
    // With a framing choice: only validators issued under the same settings reach the app, without the tag; dates never do.
    [InlineData(true, "If-None-Match", "\"x-hpf{tag}\", \"y\", W/\"z-hpf{tag}\"", "\"x\", W/\"z\"")]
    [InlineData(true, "If-None-Match", "\"y\", \"x-hpf00000000\"", null)]
    [InlineData(true, "If-None-Match", "*", "*")]
    [InlineData(true, "If-Modified-Since", "Sat, 19 Dec 2026 01:00:00 GMT", null)]
    [InlineData(true, "If-Range", "\"x-hpf{tag}\"", "\"x\"")]
    [InlineData(true, "If-Range", "Sat, 19 Dec 2026 01:00:00 GMT", null)]
    [InlineData(true, "If-Match", "\"x-hpf00000000\", \"y\"", "\"x\", \"y\"")]
    // Without one (Let the app decide): a tagged validator is from when the gate rewrote it, so it goes.
    [InlineData(false, "If-None-Match", "\"x-hpf{tag}\", \"y\"", "\"y\"")]
    [InlineData(false, "If-Modified-Since", "Sat, 19 Dec 2026 01:00:00 GMT", "Sat, 19 Dec 2026 01:00:00 GMT")]
    [InlineData(false, "If-Range", "\"x-hpf{tag}\"", null)]
    [InlineData(false, "If-None-Match", "\"y\"", "\"y\"")]
    // The app's own validators, even ones the gate can't read, pass as they came.
    [InlineData(false, "If-None-Match", "not a tag", "not a tag")]
    [InlineData(false, "If-Range", "\"y\"", "\"y\"")]
    [InlineData(true, "If-None-Match", "not a tag", null)]
    public void Request_validators_reach_the_app_only_when_they_were_issued_under_the_current_settings(bool framed, string name, string sent, string? expected)
    {
        var tag = GateValidators.Tag(GateFraming.OnlyHomePort, "https://portal.example.com", [])!;
        using var request = new HttpRequestMessage();
        request.Headers.TryAddWithoutValidation(name, sent.Replace("{tag}", tag, StringComparison.Ordinal));

        GateValidators.CleanRequest(request.Headers, framed ? tag : null, "GET");

        Assert.Equal(expected, request.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null);
    }

    [Theory]
    // A stale condition takes the range with it: the app answers with the whole page, never a part of another version.
    [InlineData(true, "\"x-hpf00000000\"", false)]
    [InlineData(true, "\"x\"", false)]
    [InlineData(true, "Sat, 19 Dec 2026 01:00:00 GMT", false)]
    [InlineData(true, "\"x-hpf{tag}\"", true)]
    [InlineData(false, "\"x-hpf{tag}\"", false)]
    [InlineData(false, "\"x\"", true)]
    [InlineData(false, "Sat, 19 Dec 2026 01:00:00 GMT", true)]
    public void A_range_whose_if_range_cant_be_kept_is_dropped_with_it(bool framed, string ifRange, bool rangeKept)
    {
        var tag = GateValidators.Tag(GateFraming.OnlyHomePort, "https://portal.example.com", [])!;
        using var request = new HttpRequestMessage();
        request.Headers.TryAddWithoutValidation("Range", "bytes=100-");
        request.Headers.TryAddWithoutValidation("If-Range", ifRange.Replace("{tag}", tag, StringComparison.Ordinal));

        GateValidators.CleanRequest(request.Headers, framed ? tag : null, "GET");

        Assert.Equal(rangeKept, request.Headers.Contains("Range"));
        Assert.Equal(rangeKept, request.Headers.Contains("If-Range"));
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("POST")]
    [InlineData("DELETE")]
    public void A_write_keeps_every_condition_and_only_loses_the_gates_tag(string method)
    {
        var tag = GateValidators.Tag(GateFraming.OnlyHomePort, "https://portal.example.com", [])!;
        using var request = new HttpRequestMessage();
        // A stale tag (other settings) and an untagged one: on a read both would be dropped, on a write they must stay.
        request.Headers.TryAddWithoutValidation("If-None-Match", "\"x-hpf00000000\", \"y\"");
        request.Headers.TryAddWithoutValidation("If-Match", $"\"z-hpf{tag}\"");
        request.Headers.TryAddWithoutValidation("If-Range", "\"r-hpf00000000\"");
        request.Headers.TryAddWithoutValidation("Range", "bytes=0-9");
        request.Headers.TryAddWithoutValidation("If-Modified-Since", "Sat, 19 Dec 2026 01:00:00 GMT");

        GateValidators.CleanRequest(request.Headers, tag, method);

        Assert.Equal("\"x\", \"y\"", string.Join(", ", request.Headers.GetValues("If-None-Match")));
        Assert.Equal("\"z\"", string.Join(", ", request.Headers.GetValues("If-Match")));
        Assert.Equal("\"r\"", string.Join(", ", request.Headers.GetValues("If-Range")));
        Assert.True(request.Headers.Contains("Range"));
        Assert.True(request.Headers.Contains("If-Modified-Since"));
    }

    [Fact]
    public void Only_homeports_own_credentials_are_dropped_and_the_organizr_cookie_only_on_request()
    {
        string[] headers =
        [
            "homeport_session=a; organizr_token_x=b; app=1; .AspNetCore.Antiforgery.abc=g; .AspNetCore.Antiforgery.other=h",
            "jellyfin_credentials=c; connect.sid=d; mpt=m; homeport_gate=e; homeport_gate_state=f; homeport_theme=t",
        ];

        Assert.Equal("app=1; .AspNetCore.Antiforgery.other=h; jellyfin_credentials=c; connect.sid=d; mpt=m; homeport_theme=t",
            GateTransforms.KeptCookies(headers, passCompatCookie: false, ".AspNetCore.Antiforgery.abc"));
        Assert.Equal("organizr_token_x=b; app=1; .AspNetCore.Antiforgery.other=h; jellyfin_credentials=c; connect.sid=d; mpt=m; homeport_theme=t",
            GateTransforms.KeptCookies(headers, passCompatCookie: true, ".AspNetCore.Antiforgery.abc"));
    }

    [Fact]
    public void Lan_lists_take_networks_and_addresses_but_not_everyone()
    {
        Assert.Equal(2, GateRules.ParseNetworks(["192.168.0.0/24", "10.0.0.5"]).Networks.Count);
        Assert.Equal("0.0.0.0/0", GateRules.ParseNetworks(["0.0.0.0/0"]).Invalid);
        Assert.Equal("::/0", GateRules.ParseNetworks(["::/0"]).Invalid);
        Assert.Equal("lan", GateRules.ParseNetworks(["lan"]).Invalid);
    }

    [Theory]
    [InlineData("0.0.0.0/1")]
    [InlineData("128.0.0.0/1")]
    [InlineData("10.0.0.0/7")]
    [InlineData("2000::/3")]
    [InlineData("fc00::/6")]
    // These hold ::ffff:0:0/96, the form every IPv4 client can arrive in.
    [InlineData("::/33")]
    [InlineData("::/64")]
    [InlineData("::/80")]
    [InlineData("::fffe:0:0/95")]
    public void A_lan_list_refuses_a_network_shorter_than_8_or_16_bits(string entry)
    {
        Assert.Null(GateRules.ParseNetworks([entry]).Invalid);
        Assert.Contains("covers a large part of the internet", GateRules.TooWide(entry), StringComparison.Ordinal);
        Assert.Contains("LAN lists are for your own networks", GateRules.TooWide(entry), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("8.0.0.0/12", "/16")]
    [InlineData("192.168.0.0/15", "/16")]
    [InlineData("::ffff:8.0.0.0/108", "/16")]
    [InlineData("2001:db8::/31", "/32")]
    public void A_lan_list_refuses_a_public_network_wider_than_16_or_32_bits(string entry, string limit)
    {
        Assert.Contains($"is a public network wider than {limit}. LAN lists are for your own networks", GateRules.TooWide(entry), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("192.168.0.0/24")]
    [InlineData("10.0.0.0/8")]
    [InlineData("172.16.0.0/12")]
    [InlineData("192.168.0.0/16")]
    [InlineData("100.64.0.0/10")]
    [InlineData("127.0.0.0/8")]
    [InlineData("169.254.0.0/16")]
    [InlineData("fc00::/7")]
    [InlineData("fe80::/10")]
    [InlineData("::1")]
    [InlineData("::ffff:192.168.0.0/120")]
    [InlineData("8.8.0.0/16")]
    [InlineData("203.0.113.7")]
    [InlineData("2001:db8::/32")]
    public void A_lan_list_takes_private_ranges_at_their_size_and_small_public_ones(string entry)
    {
        Assert.Null(GateRules.TooWide(entry));
    }

    [Fact]
    public void Lan_networks_written_in_ipv4_mapped_form_match_ipv4_clients_in_either_form()
    {
        var (lan, invalid) = GateRules.ParseNetworks(["::ffff:192.168.0.0/120", "::FFFF:10.0.0.5"]);

        Assert.Null(invalid);
        Assert.True(GateRules.IsLan(IPAddress.Parse("192.168.0.10"), lan, Trusted));
        Assert.True(GateRules.IsLan(IPAddress.Parse("::ffff:192.168.0.10"), lan, Trusted));
        Assert.True(GateRules.IsLan(IPAddress.Parse("10.0.0.5"), lan, Trusted));
        Assert.True(GateRules.IsLan(IPAddress.Parse("::ffff:10.0.0.5"), lan, Trusted));
        Assert.False(GateRules.IsLan(IPAddress.Parse("10.0.0.6"), lan, Trusted));
        Assert.False(GateRules.IsLan(IPAddress.Parse("192.168.1.10"), lan, Trusted));
        // All of IPv4 in mapped form is still everyone.
        Assert.Equal("::ffff:0.0.0.0/96", GateRules.ParseNetworks(["::ffff:0.0.0.0/96"]).Invalid);
    }

    [Theory]
    [InlineData("http://127.0.0.1/", true)]
    [InlineData("http://127.1.2.3/", true)]
    [InlineData("http://localhost/", true)]
    [InlineData("http://app.localhost/", true)]
    [InlineData("http://localhost./", true)]
    [InlineData("http://app.localhost./", true)]
    [InlineData("http://[::1]/", true)]
    [InlineData("http://[fe80::1]/", true)]
    [InlineData("http://169.254.169.254/", true)]
    [InlineData("http://0.0.0.0/", true)]
    [InlineData("http://[::ffff:127.0.0.1]/", true)]
    [InlineData("http://192.168.1.10/", false)]
    [InlineData("https://nas.example.com:5001/", false)]
    public void Local_backends_are_recognised(string url, bool local) =>
        Assert.Equal(local, GateRules.IsLocal(new Uri(url)));
}
