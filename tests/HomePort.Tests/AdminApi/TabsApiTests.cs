using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Dock;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>HomePort with a category and several kinds of tab: plain, Rigging's, one with an app address on the gate, docked ones.</summary>
public sealed class TabsApiFixture : IAsyncLifetime
{
    public TabsApiFixture() => Factory = new()
    {
        Settings = [("HomePort:PublicUrl", "https://portal.example.com")],
        TestServices = services => services.AddSingleton(new FrameCheckSettings(TimeSpan.FromMilliseconds(500), _ => App)),
    };

    public HomePortFactory Factory { get; }

    /// <summary>Stands in for every app a frame check or reachability check contacts.</summary>
    public FrameCheckFakeAppTests.FakeFrameApp App { get; } = new();

    public int MediaKey { get; private set; }

    public Dictionary<string, int> Tabs { get; } = [];

    public async ValueTask InitializeAsync() => await Factory.UpdateAsync(async db =>
    {
        var media = await CategoryRules.NewAsync(db, CancellationToken.None);
        media.Name = "Media";
        media.Image = "plugins/images/categories/media.png";
        db.Categories.Add(media);
        Tab New(string name, string url) => new() { Name = name, Url = url, Image = "plugins/images/tabs/x.png", Enabled = true, GroupId = GroupLevels.User };
        db.Tabs.AddRange(
            New("Plain", "https://plain.example.com/"),
            New("Rigged", "https://rigged.example.com/"),
            New("Gated", "https://gatedtab.example.com/"),
            New("Docked", "https://ship.example.com/"),
            New("Paired", Dock.FakeDockApp.Origin + "/"));
        await db.SaveChangesAsync();
        foreach (var tab in await db.Tabs.ToListAsync())
        {
            Tabs[tab.Name] = tab.Id;
        }

        var rigged = await db.Tabs.SingleAsync(t => t.Name == "Rigged");
        (rigged.Owner, rigged.OwnerRef) = (ItemOwner.Rigging, "app-7");
        var gated = await db.Tabs.SingleAsync(t => t.Name == "Gated");
        (gated.Type, gated.SameWindow) = (TabType.NewWindow, true);
        db.GatedApps.Add(new GatedApp { Host = "gatedtab.example.com", BackendUrl = "http://192.168.0.50/", TabId = gated.Id, MinGroupId = GroupLevels.User, InjectBar = true });
        await db.SaveChangesAsync();
        MediaKey = media.CategoryId;

        var settings = new SettingsStore(db, TimeProvider.System);
        var docks = new DockApps();
        docks.Apps[Tabs["Docked"]] = new DockApp { Origin = "https://ship.example.com", Manifest = "{}" };
        docks.Apps[Tabs["Paired"]] = new DockApp { Origin = Dock.FakeDockApp.Origin, Manifest = Dock.FakeDockApp.DefaultManifest, Grants = "search navigate" };
        await settings.SaveAsync(DockApps.Section, docks);
    });

    public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
}

public sealed partial class TabsApiTests(TabsApiFixture fixture) : IClassFixture<TabsApiFixture>
{
    private const string Base = "/api/admin/v1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomePortFactory Factory => fixture.Factory;

    [Theory]
    [InlineData("read", "GET", "/tabs", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/tabs/order", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/categories", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/categories/order", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/groups", HttpStatusCode.OK)]
    [InlineData("read", "GET", "/groups/0", HttpStatusCode.OK)]
    [InlineData("read", "POST", "/tabs", HttpStatusCode.Forbidden)]
    [InlineData("read", "PATCH", "/tabs/1", HttpStatusCode.Forbidden)]
    [InlineData("read", "DELETE", "/tabs/1", HttpStatusCode.Forbidden)]
    [InlineData("read", "PUT", "/tabs/order", HttpStatusCode.Forbidden)]
    [InlineData("read", "POST", "/categories", HttpStatusCode.Forbidden)]
    [InlineData("read", "PUT", "/categories/order", HttpStatusCode.Forbidden)]
    [InlineData("config:plan", "POST", "/tabs", HttpStatusCode.Forbidden)]
    [InlineData("config:plan", "PATCH", "/categories/1", HttpStatusCode.Forbidden)]
    [InlineData("config:apply", "GET", "/tabs", HttpStatusCode.Forbidden)]
    [InlineData("config:apply", "GET", "/groups", HttpStatusCode.Forbidden)]
    [InlineData("gate:write", "PATCH", "/tabs/1", HttpStatusCode.Forbidden)]
    [InlineData("users", "GET", "/categories", HttpStatusCode.Forbidden)]
    [InlineData("read", "PUT", "/tabs/by-name/Plain", HttpStatusCode.Forbidden)]
    [InlineData("read", "POST", "/tabs/1/frame-check", HttpStatusCode.Forbidden)]
    [InlineData("read", "GET", "/tabs/1/reachable", HttpStatusCode.Forbidden)]
    public async Task Reads_need_read_and_changes_need_config_apply(string scope, string method, string path, HttpStatusCode expected)
    {
        var (token, _) = await AgentAsync(scope);

        using var response = await SendAsync(new HttpMethod(method), path, token, method is "GET" or "DELETE" ? null : "{}");

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Forbidden)
        {
            Assert.Equal("auth.scope", await CodeAsync(response));
        }
    }

    [Fact]
    public async Task A_read_token_sees_owners_app_addresses_and_docked_tabs()
    {
        var (rigging, _) = await ServiceTokenAsync(AgentScopes.Read);

        using var tabs = await SendAsync(HttpMethod.Get, "/tabs", rigging);
        using var one = await SendAsync(HttpMethod.Get, $"/tabs/{fixture.Tabs["Rigged"]}", rigging);
        using var categories = await SendAsync(HttpMethod.Get, "/categories", rigging);
        using var groups = await SendAsync(HttpMethod.Get, "/groups", rigging);
        using var write = await SendAsync(HttpMethod.Patch, $"/tabs/{fixture.Tabs["Rigged"]}", rigging, """{ "name": "Mine" }""");

        Assert.Equal(HttpStatusCode.OK, tabs.StatusCode);
        var items = JsonElement.Parse(await tabs.Content.ReadAsStringAsync(Cancel)).GetProperty("items").EnumerateArray().ToList();
        JsonElement Tab(string name) => items.Single(t => t.GetProperty("name").GetString() == name);
        Assert.Equal(("rigging", "app-7"), (Tab("Rigged").GetProperty("owner").GetString(), Tab("Rigged").GetProperty("ownerRef").GetString()));
        Assert.Equal("homeport", Tab("Plain").GetProperty("owner").GetString());
        Assert.Equal(JsonValueKind.Null, Tab("Plain").GetProperty("gatedAppId").ValueKind);
        Assert.Equal("this-window", Tab("Gated").GetProperty("opens").GetString());
        Assert.Equal(JsonValueKind.Number, Tab("Gated").GetProperty("gatedAppId").ValueKind);
        Assert.True(Tab("Docked").GetProperty("docked").GetBoolean());
        Assert.Equal("portal", Tab("Docked").GetProperty("opens").GetString());
        Assert.Equal(4, Tab("Plain").GetProperty("group").GetInt32());
        Assert.Equal("recommended", Tab("Plain").GetProperty("frameSecurity").GetString());
        Assert.NotNull(one.Headers.ETag);
        var media = JsonElement.Parse(await categories.Content.ReadAsStringAsync(Cancel)).GetProperty("items").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == "Media");
        Assert.Equal((fixture.MediaKey, "homeport"), (media.GetProperty("categoryId").GetInt32(), media.GetProperty("owner").GetString()));
        Assert.Contains(JsonElement.Parse(await groups.Content.ReadAsStringAsync(Cancel)).GetProperty("items").EnumerateArray(),
            g => g.GetProperty("id").GetInt32() == GroupLevels.Admin);
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal("auth.scope", await CodeAsync(write));
    }

    [Fact]
    public async Task Tabs_go_through_the_tab_rules_take_if_match_and_are_audited_with_the_token()
    {
        var (token, tokenId) = await AgentAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        var name = Unique("plex");

        using var noIcon = await SendAsync(HttpMethod.Post, "/tabs", token, $$"""{ "name": "{{name}}", "url": "https://plex.example.com/" }""");
        using var taken = await SendAsync(HttpMethod.Post, "/tabs", token, """{ "name": "plain", "url": "https://x.example.com/", "image": "x.png" }""");
        using var range = await SendAsync(HttpMethod.Post, "/tabs", token, $$"""{ "name": "{{name}}", "url": "https://x.example.com/", "image": "x.png", "group": 1, "groupMax": 3 }""");
        using var unknownField = await SendAsync(HttpMethod.Post, "/tabs", token, $$"""{ "name": "{{name}}", "owner": "rigging" }""");
        using var badWords = await SendAsync(HttpMethod.Post, "/tabs", token, $$"""{ "name": "{{name}}", "opens": "sideways", "group": "Nobody" }""");
        using var noCategory = await SendAsync(HttpMethod.Post, "/tabs", token, $$"""{ "name": "{{name}}", "url": "https://x.example.com/", "image": "x.png", "categoryId": 9999 }""");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, noIcon.StatusCode);
        Assert.Equal("Tab image was not supplied", (await ProblemAsync(noIcon)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, range.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownField.StatusCode);
        var errors = (await ProblemAsync(badWords)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("opens", out _) && errors.TryGetProperty("group", out _));
        Assert.Equal("tab.category-not-found", await CodeAsync(noCategory));

        using var created = await SendAsync(HttpMethod.Post, "/tabs", token,
            $$"""{ "name": " {{name}} ", "url": "https://plex.example.com/", "image": "plex.png", "categoryId": {{fixture.MediaKey}}, "group": "User", "opens": "new-window" }""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var tab = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel));
        var id = tab.GetProperty("id").GetInt32();
        Assert.Equal($"{Base}/tabs/{id}", created.Headers.Location?.OriginalString);
        Assert.Equal((name, "homeport", true, "new-window"), (tab.GetProperty("name").GetString(), tab.GetProperty("owner").GetString(), tab.GetProperty("enabled").GetBoolean(), tab.GetProperty("opens").GetString()));
        var etag = created.Headers.ETag!.Tag;

        using var stale = await SendAsync(HttpMethod.Patch, $"/tabs/{id}", token, """{ "pingUrl": "https://plex.example.com/identity" }""", ifMatch: "\"stale\"");
        using var renamed = await SendAsync(HttpMethod.Patch, $"/tabs/{id}", token, """{ "ping": true, "pingUrl": "https://plex.example.com/identity", "localUrl": null }""", ifMatch: etag);
        using var same = await SendAsync(HttpMethod.Patch, $"/tabs/{id}", token, """{ "ping": true }""");
        using var nullFlag = await SendAsync(HttpMethod.Patch, $"/tabs/{id}", token, """{ "enabled": null }""");

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(etag, (await ProblemAsync(stale)).GetProperty("etag").GetString());
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Updated: ping, pingUrl", JsonElement.Parse(await renamed.Content.ReadAsStringAsync(Cancel)).GetProperty("message").GetString());
        Assert.Equal("No change", JsonElement.Parse(await same.Content.ReadAsStringAsync(Cancel)).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nullFlag.StatusCode);

        using var staleDelete = await SendAsync(HttpMethod.Delete, $"/tabs/{id}", token, ifMatch: etag);
        using var deleted = await SendAsync(HttpMethod.Delete, $"/tabs/{id}", token, ifMatch: renamed.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleDelete.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(await Factory.QueryAsync(db => db.Tabs.AnyAsync(t => t.Id == id, Cancel)));

        var audit = await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{tokenId}").OrderBy(a => a.Id).ToListAsync(Cancel));
        Assert.Equal(["tab.create", "tab.update", "tab.delete"], audit.Select(a => a.Action));
        Assert.Contains("Ping, PingUrl", audit[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_name_that_isnt_valid_is_refused_and_a_saved_one_can_be_corrected_or_deleted()
    {
        const string Invalid = "https://app-.bücher.example/";
        var (token, _) = await AgentAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        Tab[] saved = [.. Enumerable.Range(0, 2).Select(_ => new Tab { Name = Unique("odd"), Url = Invalid, Image = "x.png", Enabled = true, GroupId = GroupLevels.User })];
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.AddRange(saved);
            await db.SaveChangesAsync(Cancel);
        });

        using var url = await SendAsync(HttpMethod.Post, "/tabs", token, $$"""{ "name": "{{Unique("t")}}", "url": "{{Invalid}}", "image": "x.png" }""");
        using var local = await SendAsync(HttpMethod.Post, "/tabs", token, $$"""{ "name": "{{Unique("t")}}", "url": "https://x.example.com/", "localUrl": "{{Invalid}}", "image": "x.png" }""");
        using var read = await SendAsync(HttpMethod.Get, "/tabs", token);
        using var renamed = await SendAsync(HttpMethod.Patch, $"/tabs/{saved[0].Id}", token, $$"""{ "name": "{{Unique("renamed")}}" }""");
        using var corrected = await SendAsync(HttpMethod.Patch, $"/tabs/{saved[0].Id}", token, """{ "url": "https://bücher.example/" }""");
        using var one = await SendAsync(HttpMethod.Get, $"/tabs/{saved[1].Id}", token);
        using var deleted = await SendAsync(HttpMethod.Delete, $"/tabs/{saved[1].Id}", token, ifMatch: one.Headers.ETag!.Tag);

        Assert.Equal((HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity), (url.StatusCode, local.StatusCode));
        Assert.Equal(TabRules.AddressMessage, (await ProblemAsync(url)).GetProperty("title").GetString());
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK), (read.StatusCode, renamed.StatusCode, corrected.StatusCode));
        Assert.True(deleted.IsSuccessStatusCode, deleted.StatusCode.ToString());
    }

    [Fact]
    public async Task A_homeport_page_needs_a_web_address_to_become_an_app_tab()
    {
        var (token, _) = await AgentAsync(AgentScopes.ConfigApply);
        var tab = new Tab { Name = Unique("page"), Url = "api/v2/page/homepage", Image = "x.png", Type = TabType.Internal, Enabled = true, GroupId = GroupLevels.User };
        await Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
        });

        using var refused = await SendAsync(HttpMethod.Patch, $"/tabs/{tab.Id}", token, """{ "opens": "portal" }""");
        using var moved = await SendAsync(HttpMethod.Patch, $"/tabs/{tab.Id}", token, """{ "opens": "portal", "url": "https://page.example.com/" }""");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal(TabRules.AddressMessage, (await ProblemAsync(refused)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
    }

    [Fact]
    public async Task A_retried_create_with_the_same_idempotency_key_makes_one_tab()
    {
        var (token, _) = await AgentAsync(AgentScopes.ConfigApply);
        var name = Unique("retry");
        var body = $$"""{ "name": "{{name}}", "url": "https://retry.example.com/", "image": "x.png" }""";

        using var first = await SendAsync(HttpMethod.Post, "/tabs", token, body, idempotencyKey: name);
        using var retry = await SendAsync(HttpMethod.Post, "/tabs", token, body, idempotencyKey: name);
        using var reused = await SendAsync(HttpMethod.Post, "/tabs", token, body.Replace("retry.example", "other.example", StringComparison.Ordinal), idempotencyKey: name);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues(Idempotency.ReplayedHeader).Single());
        Assert.Equal(first.Headers.ETag, retry.Headers.ETag);
        Assert.Equal("idempotency.key-reused", await CodeAsync(reused));
        Assert.Equal(1, await Factory.QueryAsync(db => db.Tabs.CountAsync(t => t.Name == name, Cancel)));
    }

    [Fact]
    public async Task Showing_a_tab_to_more_people_or_loosening_its_frame_needs_admin_high()
    {
        var (token, tokenId) = await AgentAsync(AgentScopes.ConfigApply);
        var (high, _) = await RawTokenAsync(AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        using var created = await SendAsync(HttpMethod.Post, "/tabs", token,
            $$"""{ "name": "{{Unique("risky")}}", "url": "https://risky.example.com/", "image": "x.png", "enabled": false, "frameSecurity": "strict" }""");
        var path = $"/tabs/{JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt32()}";
        using var looseNew = await SendAsync(HttpMethod.Post, "/tabs", token,
            $$"""{ "name": "{{Unique("loose")}}", "url": "https://loose.example.com/", "image": "x.png", "frameSecurity": "custom", "sandbox": "allow-scripts allow-top-navigation" }""");

        using var turnOn = await SendAsync(HttpMethod.Patch, path, token, """{ "enabled": true }""");
        using var looser = await SendAsync(HttpMethod.Patch, path, token, """{ "frameSecurity": "recommended" }""");
        // Strict tells the app nothing about where it's shown; the same sandbox with HomePort's origin as the referrer
        // tells it more, as does leaving the attribute out (the page's own policy then applies).
        using var tellsOrigin = await SendAsync(HttpMethod.Patch, path, token,
            """{ "frameSecurity": "custom", "sandbox": "allow-scripts allow-same-origin allow-forms", "allow": "fullscreen", "referrerPolicy": "origin" }""");
        using var inherits = await SendAsync(HttpMethod.Patch, path, token, """{ "frameSecurity": "custom", "sandbox": "allow-scripts" }""");
        using var narrower = await SendAsync(HttpMethod.Patch, path, token, """{ "group": "Co-Admin", "frameSecurity": "custom", "sandbox": "allow-scripts", "referrerPolicy": "no-referrer" }""");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(looseNew));
        Assert.Equal("auth.high-risk", await CodeAsync(turnOn));
        Assert.Equal("auth.high-risk", await CodeAsync(looser));
        Assert.Equal("auth.high-risk", await CodeAsync(tellsOrigin));
        Assert.Equal("auth.high-risk", await CodeAsync(inherits));
        Assert.Equal(HttpStatusCode.OK, narrower.StatusCode);

        using var approved = await SendAsync(HttpMethod.Patch, path, high, """{ "enabled": true, "group": 4 }""");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var view = JsonElement.Parse(await approved.Content.ReadAsStringAsync(Cancel)).GetProperty("tab");
        Assert.Equal((true, 4, "custom"), (view.GetProperty("enabled").GetBoolean(), view.GetProperty("group").GetInt32(), view.GetProperty("frameSecurity").GetString()));

        using var guests = await SendAsync(HttpMethod.Patch, path, token, """{ "group": 999 }""");
        using var hidden = await SendAsync(HttpMethod.Patch, path, token, """{ "enabled": false }""");
        Assert.Equal("auth.high-risk", await CodeAsync(guests));
        Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
        Assert.Contains(await Factory.AuditAsync("api.refused"), a => a.Via == $"api:{tokenId}");

        // Loose settings on a tab that isn't framed still count once it's shown in the portal.
        using var window = await SendAsync(HttpMethod.Post, "/tabs", token,
            $$"""{ "name": "{{Unique("window")}}", "url": "https://window.example.com/", "image": "x.png", "opens": "new-window", "frameSecurity": "compatible" }""");
        Assert.Equal(HttpStatusCode.Created, window.StatusCode);
        using var framed = await SendAsync(HttpMethod.Patch, $"/tabs/{JsonElement.Parse(await window.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt32()}",
            token, """{ "opens": "portal" }""");
        Assert.Equal("auth.high-risk", await CodeAsync(framed));
    }

    [Fact]
    public async Task Explicit_empty_sandbox_round_trips_distinct_from_null()
    {
        var (token, _) = await RawTokenAsync(AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var name = Unique("empty-sandbox");
        using var created = await SendAsync(HttpMethod.Post, "/tabs", token,
            $$"""{ "name": "{{name}}", "url": "https://empty.example.com/", "image": "x.png", "frameSecurity": "custom", "sandbox": "", "referrerPolicy": "no-referrer" }""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var view = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(string.Empty, view.GetProperty("sandbox").GetString());
        var path = $"/tabs/{view.GetProperty("id").GetInt32()}";
        using var get = await SendAsync(HttpMethod.Get, path, token);
        Assert.Equal(string.Empty, JsonElement.Parse(await get.Content.ReadAsStringAsync(Cancel)).GetProperty("sandbox").GetString());
        using var cleared = await SendAsync(HttpMethod.Patch, path, token, """{ "sandbox": null }""");
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var updated = JsonElement.Parse(await cleared.Content.ReadAsStringAsync(Cancel)).GetProperty("tab");
        Assert.Equal(JsonValueKind.Null, updated.GetProperty("sandbox").ValueKind);
    }

    [Fact]
    public async Task A_token_limited_to_rigging_changes_only_riggings_tabs_and_categories()
    {
        var (rigging, _) = await ServiceTokenAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        var (alex, _) = await AgentAsync(AgentScopes.ConfigApply);
        var name = Unique("rigging-app");

        using var created = await SendAsync(HttpMethod.Post, "/tabs", rigging, $$"""{ "name": "{{name}}", "url": "https://app.example.com/", "image": "x.png", "ownerRef": "app-9" }""");
        var mine = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel));
        var mineId = mine.GetProperty("id").GetInt32();
        using var notYours = await SendAsync(HttpMethod.Patch, $"/tabs/{fixture.Tabs["Plain"]}", rigging, """{ "ping": true }""");
        using var notYoursToDelete = await SendAsync(HttpMethod.Delete, $"/tabs/{fixture.Tabs["Plain"]}", rigging);
        using var own = await SendAsync(HttpMethod.Patch, $"/tabs/{mineId}", rigging, """{ "ownerRef": "app-10" }""");
        using var category = await SendAsync(HttpMethod.Post, "/categories", rigging, $$"""{ "name": "{{Unique("Rigging")}}", "image": "x.png", "ownerRef": "group-1" }""");
        var mediaId = await Factory.QueryAsync(db => db.Categories.Where(c => c.Name == "Media").Select(c => c.Id).SingleAsync(Cancel));
        using var notYourCategory = await SendAsync(HttpMethod.Patch, $"/categories/{mediaId}", rigging, """{ "image": "y.png" }""");
        using var homePortRef = await SendAsync(HttpMethod.Post, "/tabs", alex, $$"""{ "name": "{{Unique("ref")}}", "url": "https://x.example.com/", "image": "x.png", "ownerRef": "x" }""");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(("rigging", "app-9"), (mine.GetProperty("owner").GetString(), mine.GetProperty("ownerRef").GetString()));
        Assert.Equal("owner.not-yours", await CodeAsync(notYours));
        Assert.Equal("owner.not-yours", await CodeAsync(notYoursToDelete));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.Created, category.StatusCode);
        var ownCategory = JsonElement.Parse(await category.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(("rigging", "group-1"), (ownCategory.GetProperty("owner").GetString(), ownCategory.GetProperty("ownerRef").GetString()));
        Assert.Equal("owner.not-yours", await CodeAsync(notYourCategory));
        Assert.Equal("owner.ref-needs-owner", await CodeAsync(homePortRef));

        // Taking the default from a HomePort tab changes that tab too.
        await Factory.UpdateAsync(db => db.Tabs.Where(t => t.Id == fixture.Tabs["Plain"]).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsDefault, true), Cancel));
        using var takeDefault = await SendAsync(HttpMethod.Patch, $"/tabs/{mineId}", rigging, """{ "default": true }""");
        Assert.Equal("owner.not-yours", await CodeAsync(takeDefault));

        // Its own tabs may move among the others; the others keep their order.
        using var read = await SendAsync(HttpMethod.Get, "/tabs/order", rigging);
        var order = JsonElement.Parse(await read.Content.ReadAsStringAsync(Cancel)).GetProperty("ids").EnumerateArray().Select(i => i.GetInt32()).ToList();
        List<int> mineFirst = [mineId, .. order.Where(i => i != mineId)];
        List<int> swapped = [.. mineFirst];
        var (a, b) = (swapped.IndexOf(fixture.Tabs["Plain"]), swapped.IndexOf(fixture.Tabs["Gated"]));
        (swapped[a], swapped[b]) = (swapped[b], swapped[a]);
        using var moveOthers = await SendAsync(HttpMethod.Put, "/tabs/order", rigging, JsonSerializer.Serialize(new { ids = swapped }));
        using var moveMine = await SendAsync(HttpMethod.Put, "/tabs/order", rigging, JsonSerializer.Serialize(new { ids = mineFirst }), ifMatch: read.Headers.ETag!.Tag);

        Assert.Equal("owner.not-yours", await CodeAsync(moveOthers));
        Assert.Equal(HttpStatusCode.OK, moveMine.StatusCode);
        Assert.Equal(mineId, await Factory.QueryAsync(db => db.Tabs.OrderBy(t => t.Order).ThenBy(t => t.Id).Select(t => t.Id).FirstAsync(Cancel)));
    }

    [Fact]
    public async Task A_tab_with_an_app_address_keeps_it_in_step_and_only_an_admin_session_changes_how_it_opens()
    {
        var (token, _) = await RawTokenAsync(AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var host = Unique("gated") + ".example.com";
        var id = 0;
        await Factory.UpdateAsync(async db =>
        {
            var gated = new Tab
            {
                Name = Unique("Gated"), Url = $"https://{host}/", Image = "x.png", Enabled = true, GroupId = GroupLevels.User,
                Type = TabType.NewWindow, SameWindow = true,
            };
            db.Tabs.Add(gated);
            await db.SaveChangesAsync(Cancel);
            db.GatedApps.Add(new GatedApp { Host = host, BackendUrl = "http://192.168.0.50/", TabId = gated.Id, MinGroupId = GroupLevels.User, InjectBar = true });
            await db.SaveChangesAsync(Cancel);
            id = gated.Id;
        });
        var path = $"/tabs/{id}";

        using var group = await SendAsync(HttpMethod.Patch, path, token, """{ "group": 2 }""");
        using var opens = await SendAsync(HttpMethod.Patch, path, token, """{ "opens": "portal" }""");
        using var address = await SendAsync(HttpMethod.Patch, path, token, """{ "url": "https://elsewhere.example.com/" }""");
        using var delete = await SendAsync(HttpMethod.Delete, path, token);
        using var rename = await SendAsync(HttpMethod.Patch, path, token, """{ "preload": true }""");

        Assert.Equal(HttpStatusCode.Forbidden, group.StatusCode);
        Assert.Contains("only an Admin", (await ProblemAsync(group)).GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, opens.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, address.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        Assert.True(await Factory.QueryAsync(db => db.GatedApps.AnyAsync(a => a.TabId == id && a.MinGroupId == GroupLevels.User, Cancel)));

        // An Admin's session may: the app address goes with "this window", audited through the API.
        var admin = await Factory.AddUserAsync(Unique("tabs-admin"), GroupLevels.Admin);
        using var session = await Factory.SignedInClientAsync(admin);
        var html = await session.GetStringAsync(new Uri("/", UriKind.Relative), Cancel);
        using var request = AdminApiTests.Request(HttpMethod.Patch, Base + path, null);
        request.Headers.Add(AdminApiAccessExtensions.AntiforgeryHeader, WebUtility.HtmlDecode(AntiforgeryToken().Match(html).Groups["value"].Value));
        request.Content = new StringContent("""{ "opens": "portal" }""", Encoding.UTF8, "application/json");
        using var portal = await session.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.OK, portal.StatusCode);
        var tab = JsonElement.Parse(await portal.Content.ReadAsStringAsync(Cancel)).GetProperty("tab");
        Assert.Equal(("portal", "http://192.168.0.50/"), (tab.GetProperty("opens").GetString(), tab.GetProperty("url").GetString()));
        Assert.False(await Factory.QueryAsync(db => db.GatedApps.AnyAsync(a => a.TabId == id, Cancel)));
        var removed = Assert.Single(await Factory.AuditAsync("gate.app.delete"));
        Assert.Equal(("api", admin.Id), (removed.Via, removed.UserId));
    }

    [Fact]
    public async Task A_docked_tab_keeps_its_address_and_frame_security()
    {
        var (token, _) = await RawTokenAsync(AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var path = $"/tabs/{fixture.Tabs["Docked"]}";

        using var address = await SendAsync(HttpMethod.Patch, path, token, """{ "url": "https://other.example.com/" }""");
        using var frame = await SendAsync(HttpMethod.Patch, path, token, """{ "frameSecurity": "strict" }""");
        using var icon = await SendAsync(HttpMethod.Patch, path, token, """{ "image": "ship.png", "url": "https://ship.example.com/" }""");

        Assert.Equal(HttpStatusCode.Conflict, address.StatusCode);
        Assert.Equal("tab.docked", await CodeAsync(address));
        Assert.Equal("tab.docked", await CodeAsync(frame));
        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        Assert.True(JsonElement.Parse(await icon.Content.ReadAsStringAsync(Cancel)).GetProperty("tab").GetProperty("docked").GetBoolean());

        // A pairing kept while the tab opened something else comes back with its grants, by how it opens or its address.
        var (plain, _) = await AgentAsync(AgentScopes.ConfigApply);
        var paired = $"/tabs/{fixture.Tabs["Paired"]}";
        using var away = await SendAsync(HttpMethod.Patch, paired, plain, """{ "opens": "new-window" }""");
        using var back = await SendAsync(HttpMethod.Patch, paired, plain, """{ "opens": "portal" }""");
        using var moved = await SendAsync(HttpMethod.Patch, paired, plain, """{ "url": "https://elsewhere.example.com/" }""");
        using var framed = await SendAsync(HttpMethod.Patch, paired, plain, """{ "opens": "portal" }""");
        using var returned = await SendAsync(HttpMethod.Patch, paired, plain, $$"""{ "url": "{{Dock.FakeDockApp.Origin}}/" }""");
        Assert.Equal(HttpStatusCode.OK, away.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(back));
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, framed.StatusCode);
        Assert.Equal("auth.high-risk", await CodeAsync(returned));
    }

    [Fact]
    public async Task Categories_go_through_the_category_rules_with_etags_and_audit()
    {
        var (token, tokenId) = await AgentAsync(AgentScopes.Read, AgentScopes.ConfigApply);
        var name = Unique("Games");

        using var taken = await SendAsync(HttpMethod.Post, "/categories", token, """{ "name": "Media", "image": "x.png" }""");
        using var noImage = await SendAsync(HttpMethod.Post, "/categories", token, $$"""{ "name": "{{name}}" }""");
        using var created = await SendAsync(HttpMethod.Post, "/categories", token, $$"""{ "name": "{{name}}", "image": "games.png" }""", idempotencyKey: name);
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt32();
        using var stale = await SendAsync(HttpMethod.Patch, $"/categories/{id}", token, """{ "default": true }""", ifMatch: "\"stale\"");
        using var changed = await SendAsync(HttpMethod.Patch, $"/categories/{id}", token, """{ "default": true }""", ifMatch: created.Headers.ETag!.Tag);
        using var read = await SendAsync(HttpMethod.Get, "/categories/order", token);
        var order = JsonElement.Parse(await read.Content.ReadAsStringAsync(Cancel)).GetProperty("ids").EnumerateArray().Select(i => i.GetInt32()).Reverse().ToList();
        using var partial = await SendAsync(HttpMethod.Put, "/categories/order", token, JsonSerializer.Serialize(new { ids = order.Skip(1) }));
        using var reordered = await SendAsync(HttpMethod.Put, "/categories/order", token, JsonSerializer.Serialize(new { ids = order }), ifMatch: read.Headers.ETag!.Tag);
        using var deleted = await SendAsync(HttpMethod.Delete, $"/categories/{id}", token);

        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noImage.StatusCode);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.True(JsonElement.Parse(await changed.Content.ReadAsStringAsync(Cancel)).GetProperty("default").GetBoolean());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, partial.StatusCode);
        Assert.Equal(order, JsonElement.Parse(await reordered.Content.ReadAsStringAsync(Cancel)).GetProperty("ids").EnumerateArray().Select(i => i.GetInt32()));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var audit = await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{tokenId}").OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Cancel));
        Assert.Equal(["category.create", "category.update", "category.reorder", "category.delete"], audit);
    }

    [Fact]
    public async Task Put_by_name_adds_the_tab_once_then_changes_only_what_the_body_gives()
    {
        var (token, tokenId) = await AgentAsync(AgentScopes.ConfigApply);
        var name = Unique("Jellyfin");
        // Field names in any case, as everywhere in the API.
        const string body = """{ "Url": "https://jf.example.com/", "image": "plugins/images/tabs/jellyfin.png", "Group": "Power User" }""";

        using var created = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{name}", token, body);
        using var again = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{name}", token, body);
        using var changed = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{name.ToUpperInvariant()}", token, """{ "pingUrl": "https://jf.example.com/health" }""");
        using var renamed = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{name}", token, """{ "name": "Something else" }""");
        using var stale = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{name}", token, """{ "ping": true }""", ifMatch: "\"stale\"");
        using var gone = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Unique("Missing")}", token, body, ifMatch: "\"stale\"");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel)).GetProperty("id").GetInt32();
        Assert.Equal($"{Base}/tabs/{id}", created.Headers.Location!.OriginalString);
        Assert.Equal(GroupLevels.PowerUser, await Factory.QueryAsync(db => db.Tabs.Where(t => t.Id == id).Select(t => t.GroupId).SingleAsync(Cancel)));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("No change", JsonElement.Parse(await again.Content.ReadAsStringAsync(Cancel)).GetProperty("message").GetString());
        var after = JsonElement.Parse(await changed.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(id, after.GetProperty("tab").GetProperty("id").GetInt32());
        Assert.Equal(name, after.GetProperty("tab").GetProperty("name").GetString());
        Assert.Equal("https://jf.example.com/health", after.GetProperty("tab").GetProperty("pingUrl").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, gone.StatusCode);
        Assert.Equal(1, await Factory.QueryAsync(db => db.Tabs.CountAsync(t => t.Name == name, Cancel)));
        var audit = await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{tokenId}" && a.Action != "api.refused").OrderBy(a => a.Id).Select(a => a.Action).ToListAsync(Cancel));
        Assert.Equal(["tab.create", "tab.update"], audit);
    }

    [Fact]
    public async Task Put_by_name_decodes_once_and_keeps_the_route_name_authoritative()
    {
        var (token, _) = await AgentAsync(AgentScopes.ConfigApply);
        var suffix = Unique("name");
        var slash = $"Movies/{suffix}";
        var literal = $"Literal%2F{suffix}";
        var unicode = $"Café-{suffix}";
        const string body = """{"url":"https://example.test/","image":"x.png"}""";
        var withName = $$"""{"name":"{{slash}}","url":"https://example.test/","image":"x.png"}""";

        using var created = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Uri.EscapeDataString(slash)}", token, withName);
        using var retry = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Uri.EscapeDataString(slash)}", token, body);
        using var lower = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Uri.EscapeDataString(slash).Replace("%2F", "%2f", StringComparison.Ordinal)}", token, body);
        // TestServer's URI handling collapses %252F before it fills Request.Path; Kestrel keeps the raw target.
        var literalCreated = await RawPutAsync(literal, token, $$"""{"name":"{{literal}}","url":"https://example.test/","image":"x.png"}""");
        var literalRetry = await RawPutAsync(literal, token, body);
        using var unicodeCreated = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Uri.EscapeDataString(unicode)}", token, body);
        using var unicodeRetry = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Uri.EscapeDataString(unicode)}", token, body);
        using var mismatch = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Uri.EscapeDataString(unicode)}", token,
            $$"""{"name":"{{unicode.Replace("é", "É", StringComparison.Ordinal)}}","url":"https://example.test/","image":"x.png"}""");
        using var authoritative = await SendAsync(HttpMethod.Put, $"/tabs/by-name/{Uri.EscapeDataString("Case-" + suffix)}", token,
            $$"""{"name":"case-{{suffix}}","url":"https://example.test/","image":"x.png"}""");

        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Cancel));
        Assert.True(retry.StatusCode == HttpStatusCode.OK, await retry.Content.ReadAsStringAsync(Cancel));
        Assert.Equal(HttpStatusCode.OK, lower.StatusCode);
        Assert.Equal(slash, JsonElement.Parse(await created.Content.ReadAsStringAsync(Cancel)).GetProperty("name").GetString());
        Assert.Equal(StatusCodes.Status201Created, literalCreated.Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, literalRetry.Response.StatusCode);
        Assert.Equal(literal, await Factory.QueryAsync(db => db.Tabs.Where(t => t.Name == literal).Select(t => t.Name).SingleAsync(Cancel)));
        Assert.Equal(HttpStatusCode.Created, unicodeCreated.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unicodeRetry.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.StatusCode);
        Assert.Equal(HttpStatusCode.Created, authoritative.StatusCode);
        Assert.Equal("Case-" + suffix, JsonElement.Parse(await authoritative.Content.ReadAsStringAsync(Cancel)).GetProperty("name").GetString());
    }

    private Task<Microsoft.AspNetCore.Http.HttpContext> RawPutAsync(string name, string token, string body) =>
        Factory.Server.SendAsync(http =>
        {
            http.Request.Method = "PUT";
            http.Request.Path = $"{Base}/tabs/by-name/{name}";
            http.Request.Headers.Authorization = "Bearer " + token;
            http.Request.Headers[HomePortFactory.RemoteAddressHeader] = "203.0.113.1";
            http.Request.ContentType = "application/json";
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            http.Features.Get<IHttpRequestFeature>()!.RawTarget = $"{Base}/tabs/by-name/{Uri.EscapeDataString(name)}";
        }, Cancel);

    [Fact]
    public async Task Frame_check_and_reachable_ask_the_tabs_own_app_and_the_check_is_kept_for_the_portal()
    {
        fixture.App.Requests.Clear();
        fixture.App.Respond = (_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add("X-Frame-Options", "DENY");
            return Task.FromResult(response);
        };
        var (token, tokenId) = await AgentAsync(AgentScopes.ConfigApply);
        var plain = fixture.Tabs["Plain"];

        try
        {
            using var check = await SendAsync(HttpMethod.Post, $"/tabs/{plain}/frame-check", token);
            using var reachable = await SendAsync(HttpMethod.Get, $"/tabs/{plain}/reachable?fresh=true", token);
            using var missing = await SendAsync(HttpMethod.Post, "/tabs/999999/frame-check", token);

            var verdict = JsonElement.Parse(await check.Content.ReadAsStringAsync(Cancel));
            Assert.Equal("blocked", verdict.GetProperty("verdict").GetString());
            Assert.True(verdict.GetProperty("suggestNewWindow").GetBoolean());
            Assert.Equal("up", JsonElement.Parse(await reachable.Content.ReadAsStringAsync(Cancel)).GetProperty("state").GetString());
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.All(fixture.App.Requests, request => Assert.Equal("plain.example.com", request.RequestUri!.Host));

            // Kept for a portal on HomePort's public address, which then opens the tab in a new window.
            await using var scope = Factory.Services.CreateAsyncScope();
            var hints = await TabFrameHints.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), Cancel);
            var tab = await Factory.QueryAsync(db => db.Tabs.AsNoTracking().SingleAsync(t => t.Id == plain, Cancel));
            Assert.True(hints.IsBlocked(tab, new Uri("https://portal.example.com")));
            var audit = await Factory.QueryAsync(db => db.AuditLog.AsNoTracking().Where(a => a.Via == $"api:{tokenId}").Select(a => a.Action).ToListAsync(Cancel));
            Assert.Equal(["tab.framecheck"], audit);
        }
        finally
        {
            fixture.App.Respond = null;
        }
    }

    private async Task<(string Token, int Id)> AgentAsync(params string[] scopes)
    {
        var owner = await Factory.AddUserAsync(Unique("tabs-admin"), GroupLevels.Admin);
        return await AdminApiTests.TokenAsync(Factory, owner, ApiToken.KindAgent, scopes);
    }

    private async Task<(string Token, int Id)> ServiceTokenAsync(params string[] scopes)
    {
        var owner = await Factory.AddUserAsync(Unique("tabs-admin"), GroupLevels.Admin);
        await using var scope = Factory.Services.CreateAsyncScope();
        var call = Confirmed.Page(scope.ServiceProvider, owner);
        var (created, error) = await ApiTokensAdmin.CreateAsync(call, new ApiTokensAdmin.TokenRequest(null, ApiTokensAdmin.ServiceDefaultDays, scopes)
        {
            Kind = ApiToken.KindService,
            AgentName = "Rigging on nas",
            OwnerScope = "rigging",
        }, Cancel);
        Assert.Null(error);
        return (created!.Token, created.Id);
    }

    /// <summary>A token with <c>admin:high</c>, which is only ever made with a two-factor code, so it's written straight to the database.</summary>
    private async Task<(string Token, int Id)> RawTokenAsync(params string[] scopes)
    {
        var owner = await Factory.AddUserAsync(Unique("tabs-admin"), GroupLevels.Admin);
        var token = ApiTokenRules.Generate();
        var row = new ApiToken
        {
            Name = "high", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes), UserId = owner.Id,
            Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
        };
        await Factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(row);
            await db.SaveChangesAsync(Cancel);
        });
        return (token, row.Id);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, string? token, string? body = null, string? ifMatch = null, string? idempotencyKey = null)
    {
        using var client = Factory.AnonymousClient();
        using var request = AdminApiTests.Request(method, Base + path, token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(ifMatch));
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add(Idempotency.Header, idempotencyKey);
        }

        return await client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response) => await AdminApiTests.ProblemAsync(response);

    private static async Task<string?> CodeAsync(HttpResponseMessage response) => (await ProblemAsync(response)).GetProperty("code").GetString();

    [GeneratedRegex("""<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex AntiforgeryToken();
}
