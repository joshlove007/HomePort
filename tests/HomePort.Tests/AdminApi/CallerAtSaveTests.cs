using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>HomePort where a test can do something while a request's body is still on its way.</summary>
public sealed class HalfwayFixture : IDisposable
{
    public HalfwayFixture() => Factory = new HomePortFactory
    {
        TestServices = services =>
        {
            services.AddTransient<IStartupFilter>(_ => new Filter(this));
            services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(new Transactions(this), new SessionReads(this)));
        },
    };

    public HomePortFactory Factory { get; }

    /// <summary>Runs once, after the first half of the next request's body was read.</summary>
    public Func<Task>? Halfway { get; set; }

    /// <summary>Runs once, just before the next write transaction takes the lock.</summary>
    public Func<Task>? BeforeLock { get; set; }

    /// <summary>Runs once, just before a request that is past signing in looks at its session again.</summary>
    public Func<Task>? BeforeCheck { get; set; }

    public void Dispose() => Factory.Dispose();

    private sealed class SessionReads(HalfwayFixture fixture) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (fixture.BeforeCheck is { } before && command.CommandText.Contains("FROM \"Sessions\"", StringComparison.Ordinal) &&
                new HttpContextAccessor().HttpContext?.User.Identity?.IsAuthenticated == true)
            {
                fixture.BeforeCheck = null;
                await before();
            }

            return result;
        }
    }

    private sealed class Transactions(HalfwayFixture fixture) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            // Only the request's own: the host's background work writes too.
            if (eventData.IsolationLevel == IsolationLevel.Serializable && new HttpContextAccessor().HttpContext is not null && fixture.BeforeLock is { } before)
            {
                fixture.BeforeLock = null;
                await before();
            }

            return result;
        }
    }

    private sealed class Filter(HalfwayFixture fixture) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (http, following) =>
            {
                if (fixture.Halfway is { } halfway && !HttpMethods.IsGet(http.Request.Method))
                {
                    fixture.Halfway = null;
                    using var whole = new MemoryStream();
                    await http.Request.Body.CopyToAsync(whole);
                    http.Request.Body = new HalvedBody(whole.ToArray(), halfway);
                }

                await following(http);
            });
            next(app);
        };
    }

    private sealed class HalvedBody(byte[] whole, Func<Task> halfway) : MemoryStream(whole)
    {
        private bool _done;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var half = Length / 2;
            if (Position < half)
            {
                return await base.ReadAsync(buffer[..(int)Math.Min(buffer.Length, half - Position)], cancellationToken);
            }

            if (!_done)
            {
                _done = true;
                await halfway();
            }

            return await base.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}

/// <summary>A change is made for its caller as they are when it's saved, not as they were when the request started.</summary>
public sealed partial class CallerAtSaveTests(HalfwayFixture fixture) : IClassFixture<HalfwayFixture>
{
    private const string Base = "/api/admin/v1";

    private readonly HomePortFactory _factory = fixture.Factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<(string Token, int Id, User Owner)> TokenAsync(params string[] scopes)
    {
        var owner = await _factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = Unique("raw"), Kind = ApiToken.KindScript, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
            Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
        };
        await _factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return (token, row.Id, owner);
    }

    private Task ChangeAsync(string what, int tokenId, int ownerId) => _factory.UpdateAsync(async db =>
    {
        var token = await db.ApiTokens.Include(t => t.User).SingleAsync(t => t.Id == tokenId);
        _ = what switch
        {
            "revoked" => (object)(token.Revoked = DateTime.UtcNow),
            "expired" => token.Expires = DateTime.UtcNow.AddSeconds(-1),
            "scopes" => token.Scopes = AgentScopes.Read,
            "network" => token.AllowedNetworks = "192.0.2.0/24",
            "owner limit" => token.OwnerScope = "rigging",
            "user" => token.User!.GroupId = GroupLevels.User,
            "co-admin" => token.User!.GroupId = GroupLevels.CoAdmin,
            "locked" => token.User!.Locked = true,
            "disabled" => token.User!.Disabled = true,
            "nothing" => ownerId,
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
        await db.SaveChangesAsync();
    });

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, string body, Func<Task>? halfway, HttpClient? client = null, string? antiforgery = null, string? key = null, bool atLock = false, string? etag = null)
    {
        using var owned = client is null ? _factory.AnonymousClient() : null;
        using var request = AdminApiTests.Request(method, path, token);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (antiforgery is not null)
        {
            request.Headers.Add(AdminApiAccessExtensions.AntiforgeryHeader, antiforgery);
        }

        if (key is not null)
        {
            request.Headers.Add(Idempotency.Header, key);
        }

        if (path == "/mcp")
        {
            request.Headers.Add("MCP-Protocol-Version", "2025-11-25");
        }

        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        fixture.Halfway = atLock ? null : halfway;
        fixture.BeforeLock = atLock ? halfway : null;
        var response = await (client ?? owned!).SendAsync(request, Cancel);
        Assert.Null(fixture.Halfway);
        Assert.Null(fixture.BeforeLock);
        return response;
    }

    [Theory]
    [InlineData("nothing", HttpStatusCode.Created, null)]
    [InlineData("revoked", HttpStatusCode.Unauthorized, "auth.token-revoked")]
    [InlineData("expired", HttpStatusCode.Unauthorized, "auth.token-expired")]
    [InlineData("user", HttpStatusCode.Unauthorized, "auth.token-refused")]
    [InlineData("co-admin", HttpStatusCode.Unauthorized, "auth.token-refused")]
    [InlineData("locked", HttpStatusCode.Unauthorized, "auth.token-refused")]
    [InlineData("disabled", HttpStatusCode.Unauthorized, "auth.token-refused")]
    [InlineData("network", HttpStatusCode.Unauthorized, "auth.token-refused")]
    [InlineData("scopes", HttpStatusCode.Forbidden, "auth.scope")]
    [InlineData("owner limit", HttpStatusCode.Forbidden, "auth.scope")]
    public async Task A_change_with_a_token_needs_it_when_its_saved(string what, HttpStatusCode expected, string? code)
    {
        foreach (var atLock in new[] { false, true })
        {
            var (token, id, owner) = await TokenAsync(AgentScopes.Read, AgentScopes.ConfigApply);
            var title = Unique("note");

            using var response = await SendAsync(HttpMethod.Post, Base + "/announcements", token, Announcement(title), () => ChangeAsync(what, id, owner.Id), atLock: atLock);

            Assert.Equal(expected, response.StatusCode);
            Assert.Equal(expected == HttpStatusCode.Created, await _factory.QueryAsync(db => db.Announcements.AnyAsync(a => a.Title == title, Cancel)));
            if (code is not null)
            {
                Assert.Equal(code, (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString());
                Assert.Single(await _factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == "api.refused" && a.UserId == owner.Id).ToListAsync(Cancel)));
            }
        }
    }

    private static string Announcement(string title) => $$"""{"title":"{{title}}","text":"Hello","groups":["User"]}""";

    [Theory]
    [InlineData("PATCH", Base + "/settings/bookmarks", """{"header":"NAME"}""", 200)]
    [InlineData("POST", Base + "/tabs", """{"name":"NAME","url":"https://app.example.com","image":"plex.png"}""", 201)]
    [InlineData("PUT", Base + "/tabs/by-name/NAME", """{"url":"https://app.example.com","image":"plex.png"}""", 201)]
    [InlineData("POST", Base + "/categories", """{"name":"NAME","image":"plex.png"}""", 201)]
    [InlineData("POST", Base + "/groups", """{"name":"NAME","image":"plex.png"}""", 201)]
    [InlineData("POST", Base + "/users", """{"username":"NAME","group":"User","password":"a long Example passphrase 1"}""", 201)]
    [InlineData("POST", Base + "/plans", """{"steps":[{"op":"category.create","body":{"name":"NAME","image":"plex.png"}}]}""", 201)]
    [InlineData("POST", "/mcp", """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"homeport_plan","arguments":{"steps":[{"op":"category.create","body":{"name":"NAME","image":"plex.png"}}]}}}""", 200)]
    public async Task Every_admin_api_change_asks_again(string method, string path, string body, int whenAllowed)
    {
        foreach (var what in new[] { "revoked", "user", "nothing" })
        {
            foreach (var atLock in new[] { false, true })
            {
                var name = Unique("made");
                var (token, id, owner) = await TokenAsync(
                    AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.ConfigPlan, AgentScopes.Users, AgentScopes.GateWrite, AgentScopes.AdminHigh);
                var before = await StateAsync();
                var etag = path.Contains("/settings/", StringComparison.Ordinal) ? await ETagAsync(path, token) : null;

                using var response = await SendAsync(new HttpMethod(method), path.Replace("NAME", name, StringComparison.Ordinal), token,
                    body.Replace("NAME", name, StringComparison.Ordinal), () => ChangeAsync(what, id, owner.Id), atLock: atLock, etag: etag);

                var text = await response.Content.ReadAsStringAsync(Cancel);
                // A plan is worked out in a transaction of its own first, so the refusal there may come from the second one; MCP
                // answers a refused tool call in its own envelope.
                Assert.True(what == "nothing" ? (int)response.StatusCode == whenAllowed : response.StatusCode == HttpStatusCode.Unauthorized || (path == "/mcp" && text.Contains("isError", StringComparison.Ordinal)),
                    $"{what}, at the lock {atLock}: {(int)response.StatusCode} {text}");
                Assert.Equal(what == "nothing", before != await StateAsync());
            }
        }
    }

    /// <summary>What the changes above would leave behind.</summary>
    private Task<string> StateAsync() => _factory.QueryAsync(async db => string.Join('|',
        await db.Tabs.CountAsync(Cancel), await db.Categories.CountAsync(Cancel), await db.Groups.CountAsync(Cancel),
        await db.Users.CountAsync(u => u.Username.StartsWith("made"), Cancel), await db.AgentPlans.CountAsync(Cancel),
        string.Join(',', await db.Settings.OrderBy(s => s.Name).Select(s => s.Name + s.Json).ToListAsync(Cancel)),
        await db.AuditLog.CountAsync(a => a.Action.StartsWith("settings."), Cancel)));

    private async Task<string?> ETagAsync(string path, string token)
    {
        using var client = _factory.AnonymousClient();
        using var read = await client.SendAsync(AdminApiTests.Request(HttpMethod.Get, path, token), Cancel);
        return read.Headers.ETag?.ToString();
    }

    [Theory]
    [InlineData("PUT", "/api/v2/config", """{"title":"NAME"}""")]
    [InlineData("POST", "/api/v2/categories", """{"category":"NAME","image":"plex.png"}""")]
    [InlineData("POST", "/api/v2/groups", """{"group":"NAME","image":"plex.png"}""")]
    [InlineData("POST", "/api/v2/users", """{"username":"NAME","password":"a long Example passphrase 1","email":"NAME@example.com"}""")]
    [InlineData("POST", "/api/v2/tabs", """{"name":"NAME","url":"https://app.example.com","image":"plex.png"}""")]
    public async Task So_does_every_Organizr_compatible_change(string method, string path, string body)
    {
        foreach (var what in new[] { "revoked", "user", "key", "nothing" })
        {
            foreach (var atLock in new[] { false, true })
            {
                var name = Unique("made");
                var (token, id, owner) = await TokenAsync(ApiTokenScopes.Admin);
                var key = what == "key" ? await NewKeyAsync() : null;
                var client = _factory.AnonymousClient();
                client.DefaultRequestHeaders.Add("Token", key ?? token);

                using var response = await SendAsync(new HttpMethod(method), path, null, body.Replace("NAME", name, StringComparison.Ordinal),
                    () => what == "key" ? NewKeyAsync() : ChangeAsync(what, id, owner.Id), client, atLock: atLock);

                var text = await response.Content.ReadAsStringAsync(Cancel);
                Assert.True(what == "nothing" ? response.IsSuccessStatusCode : response.StatusCode == HttpStatusCode.Unauthorized && text.Contains("Not Authorized", StringComparison.Ordinal),
                    $"{what}, at the lock {atLock}: {(int)response.StatusCode} {text}");
                Assert.Equal(what == "nothing", await _factory.QueryAsync(async db =>
                    await db.Categories.AnyAsync(c => c.Name == name, Cancel) || await db.Groups.AnyAsync(g => g.Name == name, Cancel) ||
                    await db.Users.AnyAsync(u => u.Username == name, Cancel) || await db.Tabs.AnyAsync(t => t.Name == name, Cancel) ||
                    await db.Settings.AnyAsync(s => s.Json.Contains(name), Cancel)));
                client.Dispose();
            }
        }
    }

    private async Task<string> NewKeyAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel);
    }

    [Theory]
    [InlineData("nothing", HttpStatusCode.Created, null)]
    [InlineData("signed out", HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData("expired", HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData("screen locked", HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData("locked", HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData("disabled", HttpStatusCode.Unauthorized, "auth.required")]
    [InlineData("co-admin", HttpStatusCode.Forbidden, "auth.level")]
    [InlineData("user", HttpStatusCode.Forbidden, "auth.level")]
    public async Task A_persons_change_needs_their_session_when_its_saved(string what, HttpStatusCode expected, string? code)
    {
        foreach (var atLock in new[] { false, true })
        {
            var (client, antiforgery, person) = await AdminAsync();
            using var owned = client;
            var title = Unique("note");

            using var response = await SendAsync(HttpMethod.Post, Base + "/announcements", null, Announcement(title), () => EndAsync(what, person.Id), client, antiforgery, atLock: atLock);

            Assert.Equal(expected, response.StatusCode);
            Assert.Equal(expected == HttpStatusCode.Created, await _factory.QueryAsync(db => db.Announcements.AnyAsync(a => a.Title == title, Cancel)));
            if (code is not null)
            {
                Assert.Equal(code, (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString());
            }
        }
    }

    private async Task<(HttpClient Client, string Antiforgery, User Person)> AdminAsync(int level = GroupLevels.Admin)
    {
        var person = await _factory.AddUserAsync(Unique("admin"), level);
        var client = await _factory.SignedInClientAsync(person);
        var page = await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Cancel);
        return (client, WebUtility.HtmlDecode(AntiforgeryToken().Match(page).Groups["value"].Value), person);
    }

    private Task EndAsync(string what, int userId) => _factory.UpdateAsync(async db =>
    {
        var session = await db.Sessions.Include(s => s.User).SingleAsync(s => s.UserId == userId);
        switch (what)
        {
            case "signed out": session.Revoked = true; break;
            case "expired": session.Expires = DateTime.UtcNow.AddSeconds(-1); break;
            case "screen locked": session.ScreenLocked = true; break;
            case "locked": session.User!.Locked = true; break;
            case "disabled": session.User!.Disabled = true; break;
            case "co-admin": session.User!.GroupId = GroupLevels.CoAdmin; break;
            case "user": session.User!.GroupId = GroupLevels.User; break;
            default: Assert.Equal("nothing", what); break;
        }

        await db.SaveChangesAsync();
    });

    [Fact]
    public async Task Moving_up_meanwhile_is_fine()
    {
        var (client, antiforgery, person) = await AdminAsync(GroupLevels.CoAdmin);
        using var owned = client;

        using var response = await SendAsync(HttpMethod.Post, Base + "/categories", null, $$"""{"name":"{{Unique("made")}}","image":"plex.png"}""",
            () => _factory.UpdateAsync(db => db.Users.Where(u => u.Id == person.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.Admin))), client, antiforgery);

        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task An_idempotency_key_doesnt_keep_that_answer()
    {
        var (client, antiforgery, person) = await AdminAsync();
        using var owned = client;
        var body = Announcement(Unique("note"));
        var key = Unique("key");
        using (var refused = await SendAsync(HttpMethod.Post, Base + "/announcements", null, body, () => EndAsync("screen locked", person.Id), client, antiforgery, key, atLock: true))
        {
            // The key's own bookkeeping takes no write transaction of this kind, so this is the change's.
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        await _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == person.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, false), Cancel));
        using var again = await SendAsync(HttpMethod.Post, Base + "/announcements", null, body, null, client, antiforgery, key);

        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
    }

    [Fact]
    public async Task A_picture_isnt_taken_from_somebody_who_was_signed_out_meanwhile()
    {
        var (client, _, person) = await AdminAsync();
        using var owned = client;
        using var file = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="));
        using var form = new MultipartFormDataContent { { file, "file", "dot.png" } };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/image", UriKind.Relative)) { Content = form };
        request.Headers.Add("Origin", "http://localhost");
        fixture.Halfway = () => EndAsync("signed out", person.Id);

        using var response = await client.SendAsync(request, Cancel);

        Assert.Null(fixture.Halfway);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await _factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == "tab.image.upload" && a.UserId == person.Id).ToListAsync(Cancel)));
    }

    [GeneratedRegex("""<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex AntiforgeryToken();
}

/// <summary>A body that takes too long is given up on, and changes nothing.</summary>
public sealed class SlowBodyTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/api/admin/v1/announcements", 31)]
    [InlineData("/mcp", 31)]
    [InlineData("/api/v2/categories", 121)]
    public async Task A_body_that_takes_too_long_is_given_up_on(string path, int seconds)
    {
        var limits = new ShortTimers();
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton<TimeProvider>(limits) };
        var owner = await factory.AddUserAsync(Unique("admin"), GroupLevels.Admin);
        var compat = path.StartsWith("/api/v2", StringComparison.Ordinal);
        var (token, _) = await AdminApiTests.TokenAsync(factory, owner, ApiToken.KindScript, compat ? ApiTokenScopes.Admin : AgentScopes.ConfigPlan);
        if (!compat)
        {
            await factory.UpdateAsync(db => db.ApiTokens.ExecuteUpdateAsync(t => t.SetProperty(x => x.Scopes, AgentScopes.Read + " " + AgentScopes.ConfigApply), Cancel));
        }

        using var client = factory.AnonymousClient();
        using var body = new StuckContent("""{"title":"Never finished","category":"Never finished",""");
        using var request = AdminApiTests.Request(HttpMethod.Post, path, compat ? null : token);
        request.Content = body;
        if (compat)
        {
            request.Headers.Add("Token", token);
        }

        // The request's own limit is the only timer of this length: it's told that its time is up straight away.
        limits.Longest = TimeSpan.FromSeconds(seconds);
        limits.Shortest = TimeSpan.FromSeconds(seconds - 1);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        body.Finish();

        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        Assert.Contains("took too long", text, StringComparison.Ordinal);
        if (!compat)
        {
            Assert.Equal("request.timeout", JsonElement.Parse(text).GetProperty("code").GetString());
        }

        Assert.False(await factory.QueryAsync(db => db.Categories.AnyAsync(c => c.Name == "Never finished", Cancel)));
    }

    // Its own "couldn't be read" answer is for a body that arrived.
    [Fact]
    public async Task A_providers_sign_out_call_that_takes_too_long_is_told_so()
    {
        var limits = new ShortTimers();
        using var factory = new HomePortFactory { TestServices = services => services.AddSingleton<TimeProvider>(limits) };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            await store.SaveAsync(OidcSettings.Section, new OidcSettings { Enabled = true }, Cancel);
            await store.SaveAsync(OidcProviderSettings.SectionFor("keycloak"), new OidcProviderSettings
            {
                Enabled = true,
                ClientId = "homeport",
                DiscoveryUrl = "https://idp.example.com/.well-known/openid-configuration",
                BackChannelLogout = true,
            }, Cancel);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName("keycloak"), "example-secret", Cancel);
        }

        using var client = factory.AnonymousClient();
        using var body = new StuckContent("logout_token=never", "application/x-www-form-urlencoded");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/oidc/keycloak/backchannel-logout", UriKind.Relative)) { Content = body };
        (limits.Shortest, limits.Longest) = (TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(121));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Cancel);
        body.Finish();

        Assert.Equal(HttpStatusCode.RequestTimeout, response.StatusCode);
        Assert.Contains("took too long", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    private sealed class ShortTimers : TimeProvider
    {
        public TimeSpan Shortest { get; set; } = TimeSpan.MaxValue;

        public TimeSpan Longest { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime >= Shortest && dueTime <= Longest ? TimeSpan.FromMilliseconds(50) : dueTime, period);
    }

    private sealed class StuckContent : HttpContent
    {
        private readonly byte[] _start;
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StuckContent(string start, string type = "application/json")
        {
            _start = Encoding.UTF8.GetBytes(start);
            Headers.ContentType = new MediaTypeHeaderValue(type);
        }

        public void Finish() => _finish.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(_start);
            await stream.FlushAsync();
            await _finish.Task;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
