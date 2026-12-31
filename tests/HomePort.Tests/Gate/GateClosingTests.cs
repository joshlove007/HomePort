using System.Net;
using System.Net.WebSockets;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>What happens to open connections when access ends (docs/gate.md "When access ends"), over real ones.</summary>
public sealed partial class GateStreamingTests
{
    private const string Lan = "192.168.1.50";

    private GateConnections Connections => fixture.Factory.Services.GetRequiredService<GateConnections>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signing_out_closes_that_sessions_connections_and_no_others(bool http2)
    {
        var host = await AddAppAsync();
        var (user, here) = await SignInAsync();
        var there = await SessionAsync(user);
        var ids = new { Socket = NewId(), Events = NewId(), Download = NewId(), Upload = NewId(), Poll = NewId() };
        using var client = Client(http2);
        using var elsewhere = await ConnectAsync(host, $"/ws?id={NewId()}", there);
        using var socket = await ConnectAsync(host, $"/ws?id={ids.Socket}", here, http2 ? client : null);
        using var upload = new DuplexContent();
        await fixture.Backend.Call(ids.Events).ToSend.Writer.WriteAsync("before", Cancel);
        var open = new[]
        {
            DrainAsync(client, Request(HttpMethod.Get, host, $"/events?id={ids.Events}", here, http2)),
            DrainAsync(client, Request(HttpMethod.Get, host, $"/download?id={ids.Download}&bytes={1L << 50}", here, http2)),
            DrainAsync(client, Request(HttpMethod.Get, host, $"/poll?id={ids.Poll}", here, http2)),
            DrainAsync(client, With(Request(HttpMethod.Post, host, $"/upload?id={ids.Upload}", here, http2), upload)),
        };
        // Keeps sending, so Kestrel's own limit for stalled uploads never ends it.
        var sending = SendUntilAsync(upload, open[^1]);
        foreach (var id in new[] { ids.Events, ids.Download, ids.Poll, ids.Upload })
        {
            await fixture.Backend.Call(id).Arrived.Task.WaitAsync(Guard, Cancel);
        }

        // Older than an ordinary request gets to finish, and still open.
        await Task.Delay(GateConnections.Grace + TimeSpan.FromSeconds(2), Cancel);
        Assert.DoesNotContain(open, request => request.IsCompleted);

        // As the sign-out page does it; nothing here asks the gate to look.
        using (var signOut = Request(HttpMethod.Get, "portal.example.com", "/test/signout", here))
        using (var portal = Client(http2: false))
        using (var done = await portal.SendAsync(signOut, Cancel))
        {
            Assert.True(done.IsSuccessStatusCode);
        }

        var goodbye = await socket.ReceiveAsync(new byte[100], Cancel).AsTask(Guard);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", Cancel);
        Assert.Equal((WebSocketMessageType.Close, WebSocketCloseStatus.PolicyViolation, "Signed out or no longer allowed"),
            (goodbye.MessageType, socket.CloseStatus, socket.CloseStatusDescription));
        // The app hears the browser's own goodbye.
        Assert.Equal((WebSocketCloseStatus.NormalClosure, "bye"), await fixture.Backend.Call(ids.Socket).Closed.Task.WaitAsync(Guard, Cancel));
        // First at the app: HomePort really ended each request, whatever the client noticed.
        foreach (var id in new[] { ids.Events, ids.Download, ids.Poll, ids.Upload })
        {
            await fixture.Backend.Call(id).Gone.Task.WaitAsync(Guard, Cancel);
        }

        foreach (var ended in open)
        {
            Assert.NotNull(await ended.WaitAsync(Guard, Cancel));
        }

        await sending;
        await EchoesAsync(elsewhere);
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(host, $"/ws?id={NewId()}", here));
        Assert.Contains("401", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("disabled account")]
    [InlineData("deleted account")]
    [InlineData("sessions ended by an admin")]
    [InlineData("expired")]
    [InlineData("locked screen")]
    [InlineData("lower group")]
    [InlineData("off the allow list")]
    [InlineData("stricter group")]
    [InlineData("stricter path rule")]
    [InlineData("LAN only")]
    [InlineData("app off", WebSocketCloseStatus.EndpointUnavailable)]
    [InlineData("app deleted", WebSocketCloseStatus.EndpointUnavailable)]
    [InlineData("app moved", WebSocketCloseStatus.EndpointUnavailable)]
    [InlineData("maintenance", WebSocketCloseStatus.EndpointUnavailable)]
    public async Task Losing_access_closes_what_is_open(string change, WebSocketCloseStatus code = WebSocketCloseStatus.PolicyViolation)
    {
        var (user, cookie) = await SignInAsync(change == "off the allow list" ? GroupLevels.Guest : GroupLevels.User);
        var host = await AddAppAsync(app => app.AllowedUserIds = change == "off the allow list" ? [user.Id] : []);
        var (_, other) = await SignInAsync(GroupLevels.Admin);
        using var socket = await ConnectAsync(host, $"/ws?id={NewId()}", cookie);
        using var admins = await ConnectAsync(host, $"/ws?id={NewId()}", other);

        await (change switch
        {
            "disabled account" => fixture.Factory.UpdateAsync(async db =>
            {
                (await db.Users.SingleAsync(u => u.Id == user.Id, Cancel)).Disabled = true;
                await db.SaveChangesAsync(Cancel);
            }),
            "deleted account" => fixture.Factory.UpdateAsync(async db =>
            {
                db.Users.Remove(await db.Users.SingleAsync(u => u.Id == user.Id, Cancel));
                await db.SaveChangesAsync(Cancel);
            }),
            "sessions ended by an admin" => fixture.Factory.UpdateAsync(db => UserRules.RevokeSessionsAsync(db, user.Id, DateTime.UtcNow, Cancel)),
            // Nothing tells HomePort about this one: the regular look finds it.
            "expired" => fixture.Factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, DateTime.UtcNow.AddMinutes(-1)), Cancel)),
            "locked screen" => fixture.Factory.UpdateAsync(async db =>
            {
                (await db.Sessions.SingleAsync(s => s.UserId == user.Id, Cancel)).ScreenLocked = true;
                await db.SaveChangesAsync(Cancel);
            }),
            "lower group" => fixture.Factory.UpdateAsync(async db =>
            {
                (await db.Users.SingleAsync(u => u.Id == user.Id, Cancel)).GroupId = GroupLevels.Guest;
                await db.SaveChangesAsync(Cancel);
            }),
            "off the allow list" => ChangeAppAsync(host, app => app.AllowedUserIds = []),
            "stricter group" => ChangeAppAsync(host, app => app.MinGroupId = GroupLevels.Admin),
            "stricter path rule" => ChangeAppAsync(host, app => app.PathRules = [new GatePathRule { Prefix = "/ws", Access = GatePathAccess.SignIn, MinGroupId = GroupLevels.Admin }]),
            "LAN only" => ChangeAppAsync(host, app => (app.Mode, app.LanCidrs) = (GateMode.LanOnly, ["192.168.1.0/24"])),
            "app off" => ChangeAppAsync(host, app => app.Enabled = false),
            "app deleted" => DeleteAppAsync(host),
            "app moved" => ChangeAppAsync(host, app => app.Host = "moved-" + app.Host),
            _ => ChangeAppAsync(host, app => app.Maintenance = true),
        });
        if (change == "expired")
        {
            await Connections.CheckAsync(Cancel);
        }

        var goodbye = await socket.ReceiveAsync(new byte[100], Cancel).AsTask(Guard);

        Assert.Equal((WebSocketMessageType.Close, code), (goodbye.MessageType, socket.CloseStatus));
        if (code == WebSocketCloseStatus.PolicyViolation && change != "LAN only")
        {
            await EchoesAsync(admins);
        }
    }

    [Fact]
    public async Task Connections_that_need_no_sign_in_stay_until_the_rule_that_let_them_in_changes()
    {
        var open = await AddAppAsync(app => app.Mode = GateMode.Open);
        var lan = await AddAppAsync(app => (app.Mode, app.LanCidrs) = (GateMode.Lan, ["192.168.1.0/24"]));
        var (_, cookie) = await SignInAsync();
        using var guest = await ConnectAsync(open, $"/ws?id={NewId()}", cookie: null);
        using var signedOut = await ConnectAsync(open, $"/ws?id={NewId()}", cookie);
        using var atHome = await ConnectAsync(lan, $"/ws?id={NewId()}", cookie: null, client: Lan);

        using (var signOut = Request(HttpMethod.Get, "portal.example.com", "/test/signout", cookie))
        using (var portal = Client(http2: false))
        using (await portal.SendAsync(signOut, Cancel))
        {
        }

        await ChangeAppAsync(open, app => app.ActivityTimeoutSeconds = 300);
        await Connections.CheckAsync(Cancel);
        await EchoesAsync(guest);
        await EchoesAsync(signedOut);
        await EchoesAsync(atHome);

        await ChangeAppAsync(lan, app => app.LanCidrs = ["10.0.0.0/8"]);
        await ChangeAppAsync(open, app => app.Mode = GateMode.Gate);

        foreach (var socket in new[] { guest, signedOut, atHome })
        {
            Assert.Equal(WebSocketMessageType.Close, (await socket.ReceiveAsync(new byte[100], Cancel).AsTask(Guard)).MessageType);
        }
    }

    [Theory]
    [InlineData(GateMode.Lan, "headers")]
    [InlineData(GateMode.Paths, "headers")]
    [InlineData(GateMode.Lan, "token")]
    [InlineData(GateMode.Paths, "token")]
    public async Task Someone_the_app_was_told_about_goes_when_they_lose_access_even_where_no_sign_in_is_needed(GateMode mode, string how)
    {
        var host = await AddAppAsync(app =>
        {
            (app.Mode, app.LanCidrs) = (mode, ["192.168.1.0/24"]);
            app.PathRules = mode == GateMode.Paths ? [new GatePathRule { Prefix = "/admin", Access = GatePathAccess.SignIn }] : [];
            (app.SendIdentityHeaders, app.PassPortalCookies) = (how == "headers", how == "token");
        });
        var untold = await AddAppAsync(app => (app.Mode, app.LanCidrs, app.SendIdentityHeaders) = (GateMode.Lan, ["192.168.1.0/24"], false));
        var (user, session) = await SignInAsync();
        var cookie = how == "token" ? $"{session}; {CompatKeys.CookiePrefix}x=theirs" : session;
        using var named = await ConnectAsync(host, $"/ws?id={NewId()}", cookie, client: Lan);
        using var guest = await ConnectAsync(host, $"/ws?id={NewId()}", cookie: null, client: Lan);
        using var nobodyKnows = await ConnectAsync(untold, $"/ws?id={NewId()}", cookie, client: Lan);

        await ChangeUserAsync(user, u => u.Disabled = true);

        var goodbye = await named.ReceiveAsync(new byte[100], Cancel).AsTask(Guard);
        Assert.Equal((WebSocketMessageType.Close, WebSocketCloseStatus.PolicyViolation), (goodbye.MessageType, named.CloseStatus));
        await EchoesAsync(guest);
        await EchoesAsync(nobodyKnows);
    }

    [Theory]
    [InlineData("user name", GateMode.Gate)]
    [InlineData("user name", GateMode.Lan)]
    [InlineData("email", GateMode.Gate)]
    [InlineData("group", GateMode.Gate)]
    [InlineData("group", GateMode.Lan)]
    [InlineData("display name", GateMode.Gate)]
    public async Task A_connection_ends_when_who_the_app_was_told_is_no_longer_true(string change, GateMode mode)
    {
        Action<GatedApp> settings = app => (app.Mode, app.LanCidrs) = (mode, ["192.168.1.0/24"]);
        var host = await AddAppAsync(settings);
        var untold = await AddAppAsync(settings + (app => app.SendIdentityHeaders = false));
        var (user, cookie) = await SignInAsync();
        using var named = await ConnectAsync(host, $"/ws?id={NewId()}", cookie, client: Lan);
        using var unnamed = await ConnectAsync(untold, $"/ws?id={NewId()}", cookie, client: Lan);

        await ChangeUserAsync(user, u => _ = change switch
        {
            "user name" => u.Username = "renamed-" + NewId(),
            "email" => u.Email = NewId() + "@example.com",
            "display name" => u.DisplayName = "Someone " + NewId(),
            // Still allowed: the app takes users and up.
            _ => (u.GroupId = GroupLevels.PowerUser).ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        await Connections.CheckAsync(Cancel);

        await EchoesAsync(unnamed);
        if (change == "display name")
        {
            await EchoesAsync(named);
            return;
        }

        var goodbye = await named.ReceiveAsync(new byte[100], Cancel).AsTask(Guard);
        Assert.Equal((WebSocketMessageType.Close, "The account changed; connect again"), (goodbye.MessageType, named.CloseStatusDescription));
        using var again = await ConnectAsync(host, $"/ws?id={NewId()}", cookie, client: Lan);
        await Connections.CheckAsync(Cancel);
        await EchoesAsync(again);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("rules")]
    public async Task A_connection_decided_before_a_change_but_followed_after_the_look_is_looked_at_again(string change)
    {
        var host = await AddAppAsync();
        var gate = fixture.Factory.Services.GetRequiredService<GateConfig>();
        var route = gate.Match(new HostString(host))!;
        var other = gate.Match(new HostString(await AddAppAsync(app => app.Mode = GateMode.Open)))!;
        var (user, _) = await SignInAsync();
        var session = await fixture.Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Cancel));
        var caller = new ForwardAuthIdentity(user.Id, user.Username, null, user.GroupId, null) { SessionId = session };
        var time = new ManualClock(DateTimeOffset.UtcNow);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        using var connections = ActivatorUtilities.CreateInstance<GateConnections>(scope.ServiceProvider, time);
        var life = new Life();
        var http = new DefaultHttpContext();
        http.Features.Set<IHttpRequestLifetimeFeature>(life);
        // Someone else's, so there's something to look at.
        using var others = connections.Open(new DefaultHttpContext(), other, ForwardAuthIdentity.Guest, told: false, connections.Now);
        await connections.StartAsync(Cancel);
        var decided = connections.Now;
        await (change == "session"
            ? fixture.Factory.UpdateAsync(db => UserRules.RevokeSessionsAsync(db, user.Id, DateTime.UtcNow, Cancel))
            : ChangeAppAsync(host, app => app.Enabled = false));
        // The look for that change is over before the request is followed.
        await Task.Delay(3 * GateConnections.Tick, Cancel);

        using var late = connections.Open(http, route, caller, told: false, decided);
        // Older than a request gets to finish, and well before the regular look.
        time.Advance(GateConnections.Grace + TimeSpan.FromSeconds(1));
        for (var i = 0; i < 50 && !life.Aborted; i++)
        {
            await Task.Delay(100, Cancel);
        }

        Assert.True(life.Aborted);
        await connections.StopAsync(Cancel);
    }

    [Fact]
    public async Task When_the_sessions_cant_be_read_people_keep_what_is_open_and_rules_still_apply()
    {
        var host = await AddAppAsync();
        var off = await AddAppAsync();
        var (user, cookie) = await SignInAsync();
        using var socket = await ConnectAsync(host, $"/ws?id={NewId()}", cookie);
        using var stopped = await ConnectAsync(off, $"/ws?id={NewId()}", cookie);
        await ChangeAppAsync(off, app => app.Enabled = false);
        await fixture.Factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE Sessions RENAME TO SessionsAway", Cancel));
        TimeSpan next;
        try
        {
            next = await Connections.CheckAsync(Cancel);
            await EchoesAsync(socket);
            Assert.Equal(WebSocketMessageType.Close, (await stopped.ReceiveAsync(new byte[100], Cancel).AsTask(Guard)).MessageType);
        }
        finally
        {
            await fixture.Factory.UpdateAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE SessionsAway RENAME TO Sessions", Cancel));
        }

        await fixture.Factory.UpdateAsync(db => UserRules.RevokeSessionsAsync(db, user.Id, DateTime.UtcNow, Cancel));
        var goodbye = await socket.ReceiveAsync(new byte[100], Cancel).AsTask(Guard);

        Assert.Equal(GateConnections.Retry, next);
        Assert.Equal(WebSocketMessageType.Close, goodbye.MessageType);
        Assert.Contains(fixture.Factory.Logs.Entries, entry => entry.Message.StartsWith("Couldn't read the sessions behind the gate's open connections", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hundreds_of_connections_are_one_lookup_and_a_young_request_gets_to_finish()
    {
        var host = await AddAppAsync();
        var route = fixture.Factory.Services.GetRequiredService<GateConfig>().Match(new HostString(host))!;
        var time = new ManualClock(DateTimeOffset.UtcNow);
        var (stays, leaves) = ((await SignInAsync()).User, (await SignInAsync()).User);
        var sessions = await fixture.Factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == stays.Id || s.UserId == leaves.Id).ToDictionaryAsync(s => s.UserId, s => s.Id, Cancel));
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        using var connections = ActivatorUtilities.CreateInstance<GateConnections>(scope.ServiceProvider, time);
        var requests = Enumerable.Range(0, 800).Select(i =>
        {
            var life = new Life();
            var http = new DefaultHttpContext();
            http.Features.Set<IHttpRequestLifetimeFeature>(life);
            var user = i % 2 == 0 ? stays : leaves;
            return (Life: life, Leaves: user == leaves, Open: connections.Open(http, route, new ForwardAuthIdentity(user.Id, user.Username, null, user.GroupId, null) { SessionId = sessions[user.Id] }, told: false, connections.Now));
        }).ToList();
        await fixture.Factory.UpdateAsync(db => UserRules.RevokeSessionsAsync(db, leaves.Id, DateTime.UtcNow, Cancel));

        var next = await connections.CheckAsync(Cancel);
        Assert.Equal(GateConnections.Grace, next);
        Assert.DoesNotContain(requests, request => request.Life.Aborted);

        time.Advance(GateConnections.Grace);
        var after = await connections.CheckAsync(Cancel);

        Assert.Equal(GateConnections.Interval, after);
        Assert.All(requests, request => Assert.Equal(request.Leaves, request.Life.Aborted));
        requests.ForEach(request => request.Open.Dispose());
        Assert.Equal(0, connections.Count);
    }

    [Fact]
    public async Task The_close_frame_waits_for_the_end_of_the_apps_frame_and_nothing_follows_it()
    {
        byte[] small = [0x82, 3, 1, 2, 3];
        byte[] medium = [0x02, 126, 1, 0, .. new byte[256]];
        byte[] large = [0x80, 127, 0, 0, 0, 0, 0, 1, 0, 0, .. new byte[65536]];
        byte[] ping = [0x89, 0];
        byte[] all = [.. small, .. medium, .. ping, .. large];
        int[] ends = [0, small.Length, small.Length + medium.Length, small.Length + medium.Length + 2, all.Length];
        byte[] close = [0x88, 5, 0x03, 0xf0, (byte)'b', (byte)'y', (byte)'e'];
        foreach (var at in new[] { 0, 1, 4, 5, 6, 8, 9, 100, 265, 266, 267, 270, 5000, all.Length - 1, all.Length })
        {
            using var sent = new MemoryStream();
            await using var stream = new GateSocketStream(sent);
            await stream.WriteAsync(all.AsMemory(0, at), Cancel);
            await stream.CloseAsync(WebSocketCloseStatus.PolicyViolation, "bye", Cancel);
            await stream.WriteAsync(all.AsMemory(at), Cancel);
            await stream.WriteAsync(small, Cancel);

            var end = ends.First(e => e >= at);
            Assert.True(sent.ToArray().AsSpan().SequenceEqual([.. all[..end], .. close]), $"Closed after {at} bytes");
        }

        // The app said goodbye first: its close frame is the last thing the browser gets.
        using var toBrowser = new MemoryStream();
        await using var done = new GateSocketStream(toBrowser);
        byte[] apps = [0x88, 2, 0x0f, 0xa1];
        foreach (var part in apps)
        {
            await done.WriteAsync(new[] { part }, Cancel);
        }

        await done.CloseAsync(WebSocketCloseStatus.PolicyViolation, "bye", Cancel);
        Assert.Equal(apps, toBrowser.ToArray());
    }

    private sealed class Life : IHttpRequestLifetimeFeature
    {
        public bool Aborted { get; private set; }

        public CancellationToken RequestAborted { get; set; }

        public void Abort() => Aborted = true;
    }

    private async Task<string> AddAppAsync(Action<GatedApp>? change = null)
    {
        var app = new GatedApp { Host = $"{NewId()}.example.com", BackendUrl = fixture.Backend.Url, AllowLocalBackend = true, MinGroupId = GroupLevels.User };
        change?.Invoke(app);
        await fixture.Factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(app);
            await db.SaveChangesAsync(Cancel);
        });
        await fixture.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
        return app.Host;
    }

    private async Task ChangeAppAsync(string host, Action<GatedApp> change)
    {
        await fixture.Factory.UpdateAsync(async db =>
        {
            change(await db.GatedApps.SingleAsync(app => app.Host == host, Cancel));
            await db.SaveChangesAsync(Cancel);
        });
        await fixture.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
    }

    private async Task ChangeUserAsync(User user, Action<User> change) =>
        await fixture.Factory.UpdateAsync(async db =>
        {
            change(await db.Users.SingleAsync(u => u.Id == user.Id, Cancel));
            await db.SaveChangesAsync(Cancel);
        });

    private async Task DeleteAppAsync(string host)
    {
        await fixture.Factory.UpdateAsync(db => db.GatedApps.Where(app => app.Host == host).ExecuteDeleteAsync(Cancel));
        await fixture.Factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);
    }

    private static async Task EchoesAsync(ClientWebSocket socket)
    {
        await socket.SendAsync("still here"u8.ToArray(), WebSocketMessageType.Text, true, Cancel);
        Assert.Equal("still here", Encoding.UTF8.GetString((await ReceiveAsync(socket)).Body));
    }

    private static HttpRequestMessage With(HttpRequestMessage request, HttpContent content)
    {
        request.Content = content;
        return request;
    }

    /// <summary>Reads the whole answer; returns what broke it off, or null when it was complete.</summary>
    private static async Task<Exception?> DrainAsync(HttpClient client, HttpRequestMessage request)
    {
        try
        {
            using (request)
            using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel))
            {
                await response.Content.CopyToAsync(Stream.Null, Cancel);
                return null;
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !Cancel.IsCancellationRequested))
        {
            // HttpClient calls it cancelled when an HTTP/2 stream is reset while its body is still being sent.
            return e;
        }
    }

    /// <summary>Sends a piece five times a second until <paramref name="request"/> ends.</summary>
    private static async Task SendUntilAsync(DuplexContent upload, Task request)
    {
        while (!request.IsCompleted)
        {
            await upload.SendAsync(new string('x', 4096));
            await Task.Delay(200, Cancel);
        }
    }
}
