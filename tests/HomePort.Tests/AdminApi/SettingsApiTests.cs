using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Tabs;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.AdminApi;

/// <summary><c>/api/admin/v1/settings/{area}</c>: what may change, who may, and that a refused change saves nothing.</summary>
public sealed partial class SettingsApiTests : IAsyncDisposable
{
    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    [Theory]
    [InlineData("portal", """{"navigationStyle":"launcher","sectionIcons":false}""", "navigationStyle", "launcher", "config.update")]
    [InlineData("bookmarks", """{"header":" Links "}""", "header", "Links", "bookmarks.settings")]
    [InlineData("speedtest", """{"menuGroupId":0}""", "menuGroupId", "0", "speedtest.settings")]
    [InlineData("chat", """{"retentionDays":30}""", "retentionDays", "30", "chat.settings")]
    [InlineData("profile-pictures", """{"cronSchedule":"5  4 * * *"}""", "cronSchedule", "5 4 * * *", "config.update")]
    [InlineData("profile-pictures", """{"gravatar":true}""", "gravatar", "True", "config.update")]
    public async Task A_change_sets_only_the_fields_it_names(string area, string body, string field, string expected, string action)
    {
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply);
        var (before, etag) = await GetAsync(area, token);

        using var response = await PatchAsync(area, token, body, etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var (after, newTag) = await GetAsync(area, token);
        Assert.Equal(response.Headers.ETag!.ToString(), newTag);
        Assert.NotEqual(etag, newTag);
        Assert.Equal(expected, after.GetProperty(field).ToString());
        var sent = JsonElement.Parse(body).EnumerateObject().Select(f => f.Name).ToHashSet();
        Assert.All(before.EnumerateObject().Where(f => !sent.Contains(f.Name)), f => Assert.Equal(f.Value.ToString(), after.GetProperty(f.Name).ToString()));
        var entry = Assert.Single(await _factory.AuditAsync(action));
        Assert.StartsWith("api:", entry.Via, StringComparison.Ordinal);

        // The same again changes nothing, so it isn't audited.
        using var again = await PatchAsync(area, token, body, newTag);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Single(await _factory.AuditAsync(action));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changing_the_profile_pictures_leaves_the_Gravatar_switch_alone(bool on)
    {
        await SaveRawAsync(AvatarSettings.Section, $$"""{"gravatar":{{(on ? "true" : "false")}}}""");
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply);
        var (_, etag) = await GetAsync("profile-pictures", token);

        using var response = await PatchAsync("profile-pictures", token, """{"overwrite":true}""", etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await _factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<AvatarSettings>(AvatarSettings.Section, Cancel));
        Assert.Equal((true, on), (saved.Overwrite, saved.Gravatar));
    }

    [Theory]
    [InlineData("portal")]
    [InlineData("bookmarks")]
    [InlineData("speedtest")]
    [InlineData("chat")]
    [InlineData("profile-pictures")]
    public async Task A_change_needs_the_etag_it_was_made_from(string area)
    {
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply);
        var (before, etag) = await GetAsync(area, token);
        var body = area switch { "portal" => """{"unsortedTabs":"bottom"}""", "profile-pictures" => """{"overwrite":true}""", _ => """{"enabled":true}""" };

        foreach (var (ifMatch, status, code) in new[]
        {
            ((string?)null, HttpStatusCode.PreconditionRequired, "precondition-required"),
            ("*", HttpStatusCode.PreconditionRequired, "precondition-required"),
            ("\"old\"", HttpStatusCode.PreconditionFailed, "precondition-failed"),
        })
        {
            using var refused = await PatchAsync(area, token, body, ifMatch);
            Assert.Equal(status, refused.StatusCode);
            Assert.Equal(code, (await ReadAsync(refused)).GetProperty("code").GetString());
        }

        Assert.Equal(before.ToString(), (await GetAsync(area, token)).View.ToString());
        using var saved = await PatchAsync(area, token, body, etag);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var stale = await PatchAsync(area, token, body, etag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
    }

    [Theory]
    [InlineData("portal", """{"unsortedTabs":"bottom","navigationStyle":"wheel"}""", "navigationStyle")]
    [InlineData("portal", """{"unsortedTabs":"bottom","iconBackgrounds":null}""", "iconBackgrounds")]
    [InlineData("portal", """{"unsortedTabs":"bottom","frameSourcesList":["https://app.example.com/path"]}""", "frameSourcesList")]
    [InlineData("portal", """{"unsortedTabs":"bottom","frameSourcesList":["https://app.example.com; script-src *"]}""", "frameSourcesList")]
    [InlineData("portal", """{"unsortedTabs":"bottom","mode":"front-door"}""", null)]
    [InlineData("bookmarks", """{"enabled":true,"header":"a\nb"}""", "header")]
    [InlineData("bookmarks", """{"enabled":true,"showHeader":null}""", null)]
    [InlineData("speedtest", """{"enabled":true,"menuGroupId":4242}""", "menuGroupId")]
    [InlineData("speedtest", """{"enabled":true,"menuGroupId":"all"}""", null)]
    [InlineData("chat", """{"enabled":true,"groupId":999}""", "groupId")]
    [InlineData("chat", """{"enabled":true,"messageLoadLimit":0}""", "messageLoadLimit")]
    [InlineData("chat", """{"enabled":true,"retentionDays":-1}""", "retentionDays")]
    [InlineData("chat", """{"enabled":true,"color":"red"}""", null)]
    [InlineData("profile-pictures", """{"overwrite":true,"cronSchedule":"every day"}""", "cronSchedule")]
    [InlineData("profile-pictures", """{"overwrite":true,"cronSchedule":null}""", "cronSchedule")]
    [InlineData("chat", "[]", null)]
    public async Task One_wrong_field_saves_nothing(string area, string body, string? field)
    {
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var (before, etag) = await GetAsync(area, token);

        using var refused = await PatchAsync(area, token, body, etag);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var problem = await ReadAsync(refused);
        Assert.Equal("validation", problem.GetProperty("code").GetString());
        if (field is not null)
        {
            Assert.Equal(field, Assert.Single(problem.GetProperty("errors").EnumerateObject()).Name);
        }

        Assert.Equal(before.ToString(), (await GetAsync(area, token)).View.ToString());
        Assert.Empty(await _factory.AuditAsync(area switch { "bookmarks" => "bookmarks.settings", "speedtest" => "speedtest.settings", "chat" => "chat.settings", _ => "config.update" }));
    }

    [Theory]
    [InlineData("""{"frameSources":"tabs"}""")]
    [InlineData("""{"frameSourcesList":["https://app.example.com"]}""")]
    public async Task Changing_what_may_be_framed_is_high_risk(string body)
    {
        var normal = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply);
        var high = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var (_, etag) = await GetAsync("portal", normal);

        using var refused = await PatchAsync("portal", normal, body, etag);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("auth.high-risk", (await ReadAsync(refused)).GetProperty("code").GetString());
        Assert.Equal(etag, (await GetAsync("portal", normal)).ETag);

        using var allowed = await PatchAsync("portal", high, body, etag);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        // With them as they are now, the other fields stay Normal risk.
        var (view, _) = await GetAsync("portal", normal);
        using var other = await PatchAsync("portal", normal,
            $$"""{"autoCollapseCategories":true,"frameSources":{{view.GetProperty("frameSources").GetRawText()}},"frameSourcesList":{{view.GetProperty("frameSourcesList").GetRawText()}}}""",
            allowed.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task The_portals_other_settings_stay_as_they_are()
    {
        await SaveRawAsync(PortalSettings.Section, """{"mode":"front-door","sandbox":"allow-scripts","fromANewerVersion":7}""");
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply);
        var (view, etag) = await GetAsync("portal", token);
        Assert.False(view.TryGetProperty("mode", out _));

        using var response = await PatchAsync("portal", token, """{"unsortedTabs":"bottom"}""", etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = JsonElement.Parse((await RawAsync(PortalSettings.Section))!);
        Assert.Equal(("front-door", "allow-scripts", 7, "bottom"),
            (stored.GetProperty("mode").GetString(), stored.GetProperty("sandbox").GetString(), stored.GetProperty("fromANewerVersion").GetInt32(), stored.GetProperty("unsortedTabs").GetString()));
    }

    [Fact]
    public async Task Settings_that_cant_be_read_arent_overwritten()
    {
        const string Broken = """{"enabled":"perhaps"}""";
        await SaveRawAsync("chat", Broken);
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply);

        using var read = await SendAsync(HttpMethod.Get, "chat", token);
        using var change = await PatchAsync("chat", token, """{"retentionDays":3}""", "\"any\"");

        foreach (var response in new[] { read, change })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("settings.unreadable", (await ReadAsync(response)).GetProperty("code").GetString());
        }

        Assert.Equal(Broken, await RawAsync("chat"));
    }

    [Fact]
    public async Task Tokens_need_the_scope_and_no_owner()
    {
        var reader = await TokenAsync(GroupLevels.Admin, AgentScopes.Read);
        var planner = await TokenAsync(GroupLevels.Admin, AgentScopes.ConfigPlan);
        var rigging = await TokenAsync(GroupLevels.Admin, [AgentScopes.Read, AgentScopes.ConfigApply], "rigging");
        var (_, etag) = await GetAsync("chat", reader);

        foreach (var (token, code) in new[] { (reader, "auth.scope"), (planner, "auth.scope"), (rigging, "owner.not-yours") })
        {
            using var refused = await PatchAsync("chat", token, """{"enabled":true}""", etag);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal(code, (await ReadAsync(refused)).GetProperty("code").GetString());
        }

        using var unread = await SendAsync(HttpMethod.Get, "chat", planner);
        Assert.Equal(HttpStatusCode.Forbidden, unread.StatusCode);
        Assert.Equal(etag, (await GetAsync("chat", reader)).ETag);
    }

    [Fact]
    public async Task A_co_admins_session_may_change_what_its_page_lets_it()
    {
        var user = await _factory.AddUserAsync("settings-co-admin", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(user);

        async Task<HttpResponseMessage> PatchAsSessionAsync(string area, string body, bool antiforgery = true)
        {
            using var read = await client.GetAsync(Url(area), Cancel);
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            using var request = new HttpRequestMessage(HttpMethod.Patch, Url(area)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.ToString());
            if (antiforgery)
            {
                await AntiforgeryAsync(client, request);
            }

            return await client.SendAsync(request, Cancel);
        }

        using var chat = await PatchAsSessionAsync("chat", """{"enabled":true}""");
        Assert.Equal(HttpStatusCode.OK, chat.StatusCode);
        using var menu = await PatchAsSessionAsync("portal", """{"autoCollapseCategories":true}""");
        Assert.Equal(HttpStatusCode.OK, menu.StatusCode);

        using var who = await PatchAsSessionAsync("chat", """{"retentionDays":3,"groupId":4}""");
        Assert.Equal(HttpStatusCode.Forbidden, who.StatusCode);
        using var pictures = await PatchAsSessionAsync("profile-pictures", """{"overwrite":true}""");
        Assert.Equal(HttpStatusCode.Forbidden, pictures.StatusCode);
        using var forged = await PatchAsSessionAsync("chat", """{"retentionDays":3}""", antiforgery: false);
        Assert.Equal("auth.antiforgery", (await ReadAsync(forged)).GetProperty("code").GetString());

        Assert.Equal(0, (await ReadAsync(await client.GetAsync(Url("chat"), Cancel))).GetProperty("retentionDays").GetInt32());
    }

    [Fact]
    public async Task A_person_confirms_its_them_before_changing_what_may_be_framed()
    {
        const string Password = "correct horse battery";
        var user = await _factory.AddUserAsync("settings-frames", GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            var saved = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
            saved.PasswordHash = HomePort.Web.Auth.LocalPasswords.Hash(saved, Password);
            await db.SaveChangesAsync(Cancel);
        });
        using var client = await _factory.SignedInClientAsync(user);
        using var read = await client.GetAsync(Url("portal"), Cancel);
        var etag = read.Headers.ETag!.ToString();

        async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(string body, string ifMatch)
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, Url("portal")) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            await AntiforgeryAsync(client, request);
            using var response = await client.SendAsync(request, Cancel);
            return (response.StatusCode, await ReadAsync(response));
        }

        foreach (var (body, ifMatch, status, code) in new[]
        {
            ("""{"unsortedTabs":"bottom","frameSourcesList":["https://app.example.com"]}""", etag, HttpStatusCode.Forbidden, "stepup.confirm"),
            ("""{"unsortedTabs":"bottom","frameSourcesList":["https://app.example.com"],"currentPassword":"wrong"}""", etag, HttpStatusCode.Forbidden, "stepup.password"),
            // What's wrong with the request is said first, without a password being checked.
            ("""{"frameSources":"some"}""", etag, HttpStatusCode.UnprocessableEntity, "validation"),
            ("""{"frameSourcesList":["https://app.example.com"]}""", "\"old\"", HttpStatusCode.PreconditionFailed, "precondition-failed"),
        })
        {
            var refused = await SendAsync(body, ifMatch);
            Assert.Equal(status, refused.Status);
            Assert.Equal(code, refused.Body.GetProperty("code").GetString());
        }

        using (var unchanged = await client.GetAsync(Url("portal"), Cancel))
        {
            Assert.Equal(etag, unchanged.Headers.ETag!.ToString());
        }

        var saved = await SendAsync($$"""{"frameSourcesList":["https://app.example.com"],"currentPassword":"{{Password}}"}""", etag);
        Assert.Equal(HttpStatusCode.OK, saved.Status);
        Assert.Equal("https://app.example.com", Assert.Single(saved.Body.GetProperty("frameSourcesList").EnumerateArray()).GetString());
        Assert.False(saved.Body.TryGetProperty("currentPassword", out _));
        Assert.DoesNotContain(await _factory.AuditAsync("config.update"), entry => entry.Detail!.Contains(Password, StringComparison.Ordinal));

        // As on the page: allowing fewer sites doesn't ask, going back to any site does.
        async Task<string> ETagAsync()
        {
            using var now = await client.GetAsync(Url("portal"), Cancel);
            return now.Headers.ETag!.ToString();
        }

        Assert.Equal(HttpStatusCode.OK, (await SendAsync("""{"frameSources":"tabs","frameSourcesList":[]}""", await ETagAsync())).Status);
        await Confirmed.HoursAreOverAsync(_factory.Services, user.Id, Cancel);
        var wider = await SendAsync("""{"frameSources":"any"}""", await ETagAsync());
        Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), (wider.Status, wider.Body.GetProperty("code").GetString()));
    }

    [Theory]
    [InlineData("portal", "portal", """{"unsortedTabs":"bottom"}""", "config.update", "Portal menu: unsortedTabs")]
    [InlineData("bookmarks", "bookmarks", """{"header":"Links"}""", "bookmarks.settings", "Bookmarks plugin: header")]
    [InlineData("bookmarks", "bookmarks", """{"enabled":true}""", "bookmarks.settings", "Bookmarks plugin: enabled True")]
    [InlineData("speedtest", "speedtest", """{"enabled":true}""", "speedtest.settings", "Speed test: enabled")]
    [InlineData("chat", "chat", """{"retentionDays":30,"enabled":false}""", "chat.settings", "Chat: retentionDays")]
    [InlineData("profile-pictures", "avatars", """{"overwrite":true}""", "config.update", "Profile pictures: overwrite")]
    [InlineData("backups", "backups", """{"keepLast":20}""", "database.backup.settings", "Backups: keep 20")]
    [InlineData("mail", "mail", """{"fromName":"Home"}""", "mail.update", "Email settings: fromName")]
    [InlineData("security-alerts", "securityAlerts", """{"failedSignInCount":3}""", "alerts.settings", "Changed: failedSignInCount.")]
    public async Task The_audit_log_names_what_changed_and_what_a_newer_version_wrote_stays(string area, string section, string body, string action, string detail)
    {
        await SaveRawAsync(SectionOf(section), """{"fromANewerVersion":{"a":[7]}}""");
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var (_, etag) = await GetAsync(area, token);

        using var response = await PatchAsync(area, token, body, etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith(detail, Assert.Single(await _factory.AuditAsync(action)).Detail, StringComparison.Ordinal);
        Assert.Equal(7, JsonElement.Parse((await RawAsync(SectionOf(section)))!).GetProperty("fromANewerVersion").GetProperty("a")[0].GetInt32());

        static string SectionOf(string name) => name switch
        {
            "avatars" => HomePort.Web.Users.Avatars.AvatarSettings.Section,
            "securityAlerts" => HomePort.Web.SecurityAlerts.SecurityAlertSettings.Section,
            "backups" => HomePort.Web.Backups.BackupSettings.Section,
            "mail" => HomePort.Web.Mail.MailSettings.Section,
            "speedtest" => HomePort.Web.Plugins.Speedtest.SpeedtestSettings.Section,
            "bookmarks" => HomePort.Web.Bookmarks.BookmarksSettings.Section,
            _ => name,
        };
    }

    [Fact]
    public async Task Without_read_a_token_is_told_only_what_it_sent()
    {
        var reader = await TokenAsync(GroupLevels.Admin, AgentScopes.Read);
        var writer = await TokenAsync(GroupLevels.Admin, AgentScopes.ConfigApply);
        var (_, etag) = await GetAsync("chat", reader);

        using var stale = await PatchAsync("chat", writer, """{"retentionDays":3}""", "\"old\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Null(stale.Headers.ETag);
        Assert.DoesNotContain(etag.Trim('"'), await stale.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        using var saved = await PatchAsync("chat", writer, """{"retentionDays":3}""", etag);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Null(saved.Headers.ETag);
        Assert.Equal("""{"retentionDays":3}""", await saved.Content.ReadAsStringAsync(Cancel));
    }

    private static string Url(string area) => "/api/admin/v1/settings/" + area;

    private static async Task AntiforgeryAsync(HttpClient client, HttpRequestMessage request)
    {
        var page = await client.GetStringAsync("/", Cancel);
        var token = Regex.Match(page, """<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""").Groups["value"].Value;
        request.Headers.Add(AdminApiAccessExtensions.AntiforgeryHeader, WebUtility.HtmlDecode(token));
    }

    private Task<string> TokenAsync(int group, params string[] scopes) => TokenAsync(group, scopes, null);

    private async Task<string> TokenAsync(int group, string[] scopes, string? ownerScope)
    {
        var owner = await _factory.AddUserAsync("settings-" + Guid.NewGuid().ToString("N")[..8], group);
        var token = ApiTokenRules.Generate();
        await _factory.UpdateAsync(async db =>
        {
            db.ApiTokens.Add(new ApiToken
            {
                Name = "settings", Kind = ApiToken.KindAgent, TokenHash = ApiToken.HashOf(token), Scopes = ApiTokenScopes.Format(scopes),
                UserId = owner.Id, OwnerScope = ownerScope, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
            });
            await db.SaveChangesAsync(Cancel);
        });
        return token;
    }

    private async Task<(JsonElement View, string ETag)> GetAsync(string area, string token)
    {
        using var response = await SendAsync(HttpMethod.Get, area, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await ReadAsync(response), response.Headers.ETag!.ToString());
    }

    private Task<HttpResponseMessage> PatchAsync(string area, string token, string body, string? ifMatch) =>
        SendAsync(HttpMethod.Patch, area, token, body, ifMatch);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string area, string token, string? body = null, string? ifMatch = null)
    {
        using var client = _factory.AnonymousClient();
        using var request = AdminApiTests.Request(method, Url(area), token);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, Cancel);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) => JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));

    private Task SaveRawAsync(string section, string json) => _factory.UpdateAsync(async db =>
    {
        // A new install starts with some of them saved (NewInstallDefaults).
        await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Cancel);
        db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow });
        await db.SaveChangesAsync(Cancel);
    });

    private async Task<string?> RawAsync(string section)
    {
        string? json = null;
        await _factory.UpdateAsync(async db => json = await db.Settings.AsNoTracking().Where(s => s.Name == section).Select(s => s.Json).FirstOrDefaultAsync(Cancel));
        return json;
    }
}
