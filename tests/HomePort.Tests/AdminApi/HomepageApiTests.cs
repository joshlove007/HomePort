using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using Microsoft.EntityFrameworkCore;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

public sealed class HomepageApiTests : IDisposable
{
    private const string Base = "/api/admin/v1";

    private readonly HomePortFactory factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    [Theory]
    [InlineData("config:apply", "GET", "/homepage/widgets")]
    [InlineData("config:apply", "GET", "/homepage/widgets/welcome")]
    [InlineData("read", "PUT", "/homepage/widgets/welcome")]
    [InlineData("read", "PUT", "/homepage/order")]
    [InlineData("config:apply", "GET", "/announcements")]
    [InlineData("config:apply", "GET", "/announcements/1")]
    [InlineData("read", "POST", "/announcements")]
    [InlineData("read", "PATCH", "/announcements/1")]
    [InlineData("read", "DELETE", "/announcements/1")]
    public async Task The_resources_need_their_scopes(string scope, string method, string path)
    {
        var (token, _) = await TokenAsync(scope);
        using var response = await SendAsync(new HttpMethod(method), path, token, method is "GET" or "DELETE" ? null : "{}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("auth.scope", await CodeAsync(response));
    }

    [Fact]
    public async Task Homepage_widgets_report_order_refresh_status_and_etags_and_refuse_wider_access()
    {
        var (token, tokenId) = await TokenAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        var (high, highId) = await RawTokenAsync(AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        const string widget = "welcome";
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = widget, Enabled = false, Order = 30, RequiredGroupId = GroupLevels.User });
            await db.SaveChangesAsync(Cancel);
        });

        using var initial = await SendAsync(HttpMethod.Get, $"/homepage/widgets/{widget}", token);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        var before = await JsonAsync(initial);
        Assert.Equal(widget, before.GetProperty("type").GetString());
        Assert.True(before.GetProperty("installed").GetBoolean());
        Assert.False(before.GetProperty("enabled").GetBoolean());
        Assert.Equal("off", before.GetProperty("status").GetString());
        Assert.Equal(GroupLevels.User, before.GetProperty("group").GetInt32());
        Assert.Equal(JsonValueKind.Null, before.GetProperty("refreshSeconds").ValueKind);
        Assert.NotNull(initial.Headers.ETag);

        using var list = await SendAsync(HttpMethod.Get, "/homepage/widgets", token);
        var items = (await JsonAsync(list)).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(items, i => i.GetProperty("type").GetString() == widget);
        Assert.Equal(items.Count, items.Select(i => i.GetProperty("order").GetInt32()).Distinct().Count());
        Assert.Equal(items.Single(i => i.GetProperty("type").GetString() == widget).GetProperty("order").GetInt32(),
            before.GetProperty("order").GetInt32());

        using var stale = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"refreshSeconds":20}""", "\"stale\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(initial.Headers.ETag, stale.Headers.ETag);
        using var on = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"enabled":true}""");
        Assert.Equal("auth.high-risk", await CodeAsync(on));
        using var widen = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"group":"everyone"}""");
        Assert.Equal(HttpStatusCode.OK, widen.StatusCode); // A disabled widget still shows to nobody.
        using var enabled = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", high, """{"enabled":true}""");
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        using var afterOn = await SendAsync(HttpMethod.Get, $"/homepage/widgets/{widget}", token);
        var etag = afterOn.Headers.ETag!.Tag;
        using var cannotWiden = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"group":"User"}""");
        Assert.Equal(HttpStatusCode.OK, cannotWiden.StatusCode); // Narrowing from everyone is Normal.
        using var wider = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"group":"Anyone signed in"}""");
        Assert.Equal("auth.high-risk", await CodeAsync(wider));
        using var narrow = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"enabled":false,"group":"Admin","refreshSeconds":20}""", etag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, narrow.StatusCode);
        using var current = await SendAsync(HttpMethod.Get, $"/homepage/widgets/{widget}", token);
        using var changed = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"enabled":false,"group":"Admin","refreshSeconds":20}""", current.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var saved = await JsonAsync(changed);
        Assert.Equal(20, saved.GetProperty("refreshSeconds").GetInt32());
        Assert.Equal(GroupLevels.Admin, saved.GetProperty("group").GetInt32());
        Assert.False(saved.GetProperty("enabled").GetBoolean());
        using var reset = await SendAsync(HttpMethod.Put, $"/homepage/widgets/{widget}", token, """{"refreshSeconds":null}""", changed.Headers.ETag!.Tag);
        Assert.Equal(JsonValueKind.Null, (await JsonAsync(reset)).GetProperty("refreshSeconds").ValueKind);

        var audit = await factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{tokenId}" || a.Via == $"api:{highId}")
            .Where(a => a.Action == "homepage.update").Select(a => a.Via).ToListAsync(Cancel));
        Assert.Contains($"api:{tokenId}", audit);
        Assert.Contains($"api:{highId}", audit);
    }

    [Fact]
    public async Task Homepage_group_names_win_over_aliases_and_reordering_keeps_the_rest()
    {
        var (token, _) = await TokenAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        await factory.UpdateAsync(async db =>
        {
            db.Groups.Add(new Group { Id = 151, Name = "Anyone signed in" });
            db.Groups.Add(new Group { Id = 152, Name = "Everyone" });
            db.HomepageItems.Add(new HomepageItem { Type = "bookmarks", Order = 60 });
            await db.SaveChangesAsync(Cancel);
        });

        using var byName = await SendAsync(HttpMethod.Put, "/homepage/widgets/welcome", token, """{"group":"anyone SIGNED in"}""");
        Assert.Equal(151, (await JsonAsync(byName)).GetProperty("group").GetInt32());
        using var everyone = await SendAsync(HttpMethod.Put, "/homepage/widgets/welcome", token, """{"group":"Everyone"}""");
        Assert.Equal(152, (await JsonAsync(everyone)).GetProperty("group").GetInt32());
        using var invalid = await SendAsync(HttpMethod.Put, "/homepage/widgets/welcome", token, """{"group":"not a group"}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var badRefresh = await SendAsync(HttpMethod.Put, "/homepage/widgets/welcome", token, """{"refreshSeconds":1}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badRefresh.StatusCode);
        using var missing = await SendAsync(HttpMethod.Get, "/homepage/widgets/not-installed", token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var order = await SendAsync(HttpMethod.Put, "/homepage/order", token, """{"types":["bookmarks","welcome","welcome"]}""");
        Assert.Equal(HttpStatusCode.OK, order.StatusCode);
        var items = (await JsonAsync(order)).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["bookmarks", "welcome"], items.Take(2).Select(i => i.GetProperty("type").GetString()));
        Assert.Equal([1, 2], items.Take(2).Select(i => i.GetProperty("order").GetInt32()));
        Assert.True(items.Count > 2);
        using var single = await SendAsync(HttpMethod.Get, "/homepage/widgets/welcome", token);
        Assert.Equal(2, (await JsonAsync(single)).GetProperty("order").GetInt32());
    }

    [Fact]
    public async Task Widget_status_checks_use_the_bearer_tokens_owner()
    {
        var (token, _) = await TokenAsync(AgentScopes.Read);
        await factory.UpdateAsync(async db =>
        {
            db.HomepageItems.Add(new HomepageItem { Type = "speedtest", Enabled = true, Order = 1 });
            await db.SaveChangesAsync(Cancel);
            await new SettingsStore(db, TimeProvider.System).SaveAsync("speedtest",
                new Dictionary<string, JsonNode?> { ["enabled"] = true, ["menuGroupId"] = GroupLevels.CoAdmin }, Cancel);
        });

        using var single = await SendAsync(HttpMethod.Get, "/homepage/widgets/speedtest", token);
        using var list = await SendAsync(HttpMethod.Get, "/homepage/widgets", token);
        Assert.Equal("ok", (await JsonAsync(single)).GetProperty("status").GetString());
        Assert.Equal("ok", (await JsonAsync(list)).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("type").GetString() == "speedtest").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Announcements_use_admins_the_same_rules_idempotency_etags_and_the_token_via()
    {
        var (token, tokenId) = await TokenAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        var (high, highId) = await RawTokenAsync(AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var coAdmin = await factory.AddUserAsync(Unique("home-co"), GroupLevels.CoAdmin);
        using var session = await factory.SignedInClientAsync(coAdmin);
        using var levelRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(Base + "/announcements", UriKind.Relative))
        {
            Content = new StringContent("""{"title":"Not allowed"}""", Encoding.UTF8, "application/json"),
        };
        var page = await session.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Cancel);
        var verification = System.Text.RegularExpressions.Regex.Match(page, """<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""");
        if (verification.Success)
        {
            levelRequest.Headers.Add("RequestVerificationToken", verification.Groups[1].Value);
        }

        using var level = await session.SendAsync(levelRequest, Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, level.StatusCode);
        Assert.Equal("auth.level", await CodeAsync(level));

        var title = Unique("api-note");
        var body = $$"""{"title":"{{title}}","text":"A note","groups":["User"],"severity":"warning","dismissible":false}""";
        var key = Unique("key");
        using var created = await SendAsync(HttpMethod.Post, "/announcements", token, body, idempotency: key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var view = await JsonAsync(created);
        var id = view.GetProperty("id").GetInt32();
        Assert.Equal("warning", view.GetProperty("severity").GetString());
        Assert.Equal([GroupLevels.User], view.GetProperty("groups").EnumerateArray().Select(g => g.GetInt32()));
        Assert.False(view.GetProperty("dismissible").GetBoolean());
        Assert.Equal(0, view.GetProperty("dismissed").GetInt32());
        Assert.NotNull(created.Headers.ETag);
        Assert.Equal($"/api/admin/v1/announcements/{id}", created.Headers.Location?.OriginalString);

        using var replay = await SendAsync(HttpMethod.Post, "/announcements", token, body, idempotency: key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Idempotency-Replayed").Single());
        using var get = await SendAsync(HttpMethod.Get, $"/announcements/{id}", token);
        Assert.Equal(id, (await JsonAsync(get)).GetProperty("id").GetInt32());
        using var list = await SendAsync(HttpMethod.Get, "/announcements", token);
        Assert.Contains((await JsonAsync(list)).GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetInt32() == id);

        using var stale = await SendAsync(HttpMethod.Patch, $"/announcements/{id}", token, """{"title":"New"}""", "\"stale\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(created.Headers.ETag, stale.Headers.ETag);
        using var publicDenied = await SendAsync(HttpMethod.Patch, $"/announcements/{id}", token, """{"public":true,"groups":[]}""");
        Assert.Equal("auth.high-risk", await CodeAsync(publicDenied));
        using var publicOk = await SendAsync(HttpMethod.Patch, $"/announcements/{id}", high, """{"public":true,"groups":[],"severity":"critical"}""");
        Assert.Equal(HttpStatusCode.OK, publicOk.StatusCode);
        Assert.True((await JsonAsync(publicOk)).GetProperty("public").GetBoolean());
        using var publicEdit = await SendAsync(HttpMethod.Patch, $"/announcements/{id}", token, """{"text":"Still public"}""");
        Assert.Equal("auth.high-risk", await CodeAsync(publicEdit));
        using var takeOff = await SendAsync(HttpMethod.Patch, $"/announcements/{id}", token, """{"public":false,"text":"No longer public"}""");
        Assert.Equal(HttpStatusCode.OK, takeOff.StatusCode);
        using var deleted = await SendAsync(HttpMethod.Delete, $"/announcements/{id}", token, ifMatch: takeOff.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await SendAsync(HttpMethod.Get, $"/announcements/{id}", token);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        var audit = await factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{tokenId}" || a.Via == $"api:{highId}")
            .Where(a => a.Action.StartsWith("announcement.")).Select(a => new { a.Action, a.Via }).ToListAsync(Cancel));
        Assert.Equal(["announcement.create", "announcement.update", "announcement.update", "announcement.delete"],
            audit.Where(a => a.Via == $"api:{tokenId}" || a.Via == $"api:{highId}").Select(a => a.Action));
        Assert.Contains(audit, a => a.Via == $"api:{highId}");
    }

    [Fact]
    public async Task Announcements_refuse_invalid_fields_and_public_group_targets_and_replay_the_same_key()
    {
        var (token, _) = await TokenAsync(AgentScopes.ConfigApply);
        var (high, _) = await RawTokenAsync(AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var title = Unique("api-public");
        var publicBody = $$"""{"title":"{{title}}","public":true}""";
        using var refused = await SendAsync(HttpMethod.Post, "/announcements", token, publicBody);
        Assert.Equal("auth.high-risk", await CodeAsync(refused));
        var key = Unique("same-key");
        using var created = await SendAsync(HttpMethod.Post, "/announcements", high, publicBody, idempotency: key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var replay = await SendAsync(HttpMethod.Post, "/announcements", high, publicBody, idempotency: key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal((await JsonAsync(created)).GetProperty("id").GetInt32(), (await JsonAsync(replay)).GetProperty("id").GetInt32());
        using var reused = await SendAsync(HttpMethod.Post, "/announcements", high, """{"title":"Different"}""", idempotency: key);
        Assert.Equal("idempotency.key-reused", await CodeAsync(reused));

        using var empty = await SendAsync(HttpMethod.Post, "/announcements", token, """{}""");
        using var invalid = await SendAsync(HttpMethod.Post, "/announcements", token, """{"title":"Invalid","severity":"1","groups":[true]}""");
        using var targeted = await SendAsync(HttpMethod.Post, "/announcements", high, """{"title":"No public group","public":true,"groups":["User"]}""");
        using var dates = await SendAsync(HttpMethod.Post, "/announcements", token, """{"title":"Bad dates","starts":"2026-12-23T00:00:00Z","ends":"2026-12-22T00:00:00Z"}""");
        Assert.All([empty, invalid, targeted, dates], response => Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode));
    }

    [Fact]
    public async Task Announcement_dates_require_an_offset_and_are_stored_in_utc()
    {
        var (token, _) = await TokenAsync(AgentScopes.ConfigApply);
        var title = Unique("api-date");
        using var invalid = await SendAsync(HttpMethod.Post, "/announcements", token,
            $$"""{"title":"{{title}}","starts":"2026-12-23T00:00:00"}""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var valid = await SendAsync(HttpMethod.Post, "/announcements", token,
            $$"""{"title":"{{title}}","starts":"2026-12-23T00:00:00-06:00","ends":"2026-12-24T00:00:00Z"}""");
        Assert.Equal(HttpStatusCode.Created, valid.StatusCode);
        var view = await JsonAsync(valid);
        Assert.Equal(new DateTime(2026, 12, 23, 6, 0, 0, DateTimeKind.Utc), view.GetProperty("starts").GetDateTime());
        Assert.Equal(new DateTime(2026, 12, 24, 0, 0, 0, DateTimeKind.Utc), view.GetProperty("ends").GetDateTime());
        var id = view.GetProperty("id").GetInt32();
        using var clear = await SendAsync(HttpMethod.Patch, $"/announcements/{id}", token, """{"ends":null}""");
        Assert.Equal(JsonValueKind.Null, (await JsonAsync(clear)).GetProperty("ends").ValueKind);
    }

    private async Task<(string Token, int Id)> TokenAsync(params string[] scopes)
    {
        var owner = await factory.AddUserAsync(Unique("home-admin"), GroupLevels.Admin);
        return await AdminApiTests.TokenAsync(factory, owner, ApiToken.KindAgent, scopes);
    }

    private async Task<(string Token, int Id)> RawTokenAsync(params string[] scopes)
    {
        var owner = await factory.AddUserAsync(Unique("home-admin"), GroupLevels.Admin);
        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = "high", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
            Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
        };
        await factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return (token, row.Id);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? token, string? body = null, string? ifMatch = null, string? idempotency = null)
    {
        using var client = factory.AnonymousClient();
        using var request = AdminApiTests.Request(method, Base + path, token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(ifMatch));
        }

        if (idempotency is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotency);
        }

        return await client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await AdminApiTests.ProblemAsync(response)).GetProperty("code").GetString();
}
