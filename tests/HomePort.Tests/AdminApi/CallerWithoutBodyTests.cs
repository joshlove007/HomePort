using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Integrations.Indexers;
using HomePort.Integrations.Ombi;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.Seerr;
using HomePort.Web.AdminApi;
using HomePort.Web.Auth;
using HomePort.Web.Bookmarks;
using HomePort.Web.Compat;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Plugins.Chat;
using HomePort.Web.Plugins.HealthChecks;
using HomePort.Web.Plugins.ShuckStop;
using HomePort.Web.Sso.Plex;
using HomePort.Web.Sso.Seerr;
using HomePort.Web.Tabs;
using HomePort.Web.Users;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HomePort.Tests.CompatCalls;

namespace HomePort.Tests.AdminApi;

/// <summary>The same as <see cref="CallerAtSaveTests"/> where there's no body to wait for, and where the refusal has to reach the caller.</summary>
public sealed partial class CallerWithoutBodyTests(HalfwayFixture fixture) : IClassFixture<HalfwayFixture>
{
    private const string Password = "a long Example passphrase 1";

    private readonly HomePortFactory _factory = fixture.Factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private async Task<(HttpClient Client, User Person)> PersonAsync(int level = GroupLevels.Admin)
    {
        var person = await _factory.AddUserAsync(Unique("admin"), level);
        return (await _factory.SignedInClientAsync(person), person);
    }

    private Task SignOutAsync(int userId) => _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true)));

    private Task LockScreenAsync(int userId) => _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, true)));

    private async Task SaveAsync(string section, object value) =>
        await _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(section, value, Cancel));

    private async Task WidgetAsync(string type, string section, object settings, string? secret = null)
    {
        await SaveAsync(section, settings);
        await _factory.UpdateAsync(async db =>
        {
            if (!await db.HomepageItems.AnyAsync(i => i.Type == type, Cancel))
            {
                db.HomepageItems.Add(new HomepageItem { Type = type, Enabled = true, Order = 1, RequiredGroupId = GroupLevels.User });
                await db.SaveChangesAsync(Cancel);
            }
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(secret ?? $"homepage.{type}.apiKey", "example-key", Cancel);
    }

    private static HttpRequestMessage Request(string method, string path, string? body = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), new Uri(path, UriKind.Relative));
        request.Headers.Add("Origin", "http://localhost");
        request.Headers.Add("X-HomePort-Homepage", "1");
        request.Headers.Add(ChatAccess.ClientHeader, "1");
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return request;
    }

    /// <summary>Sends it, with <paramref name="meanwhile"/> between signing in and the change.</summary>
    private async Task<(HttpStatusCode Status, string Text, Uri? Location)> SendAsync(HttpClient client, HttpRequestMessage request, Func<Task>? meanwhile, bool atLock)
    {
        using (request)
        {
            fixture.BeforeLock = atLock ? meanwhile : null;
            fixture.BeforeCheck = atLock ? null : meanwhile;
            using var response = await client.SendAsync(request, Cancel);
            var asked = fixture is { BeforeLock: null, BeforeCheck: null };
            (fixture.BeforeLock, fixture.BeforeCheck) = (null, null);
            var text = await response.Content.ReadAsStringAsync(Cancel);
            Assert.True(asked, $"{request.Method} {request.RequestUri} didn't ask again: {(int)response.StatusCode} {text}");
            return (response.StatusCode, text, response.Headers.Location);
        }
    }

    [Theory]
    [InlineData("DELETE", "/api/v2/categories/CATEGORY", true)]
    [InlineData("DELETE", "/api/v2/plugins/bookmark/tabs/BOOKMARK", true)]
    [InlineData("GET", "/api/v2/plugins/bookmark/setup/category", true)]
    [InlineData("DELETE", "/api/plugins/chat/messages/MESSAGE", true)]
    [InlineData("DELETE", "/api/v2/image/IMAGE", false)]
    [InlineData("POST", "/api/v2/backup", false)]
    [InlineData("DELETE", "/api/v2/backup/BACKUP", false)]
    [InlineData("PUT", "/api/v2/database/journal/WAL", false)]
    [InlineData("POST", "/api/v2/sso/jellyfin/plugin", false)]
    [InlineData("DELETE", "/api/v2/token/SESSION", true)]
    [InlineData("POST", "/api/v2/homepage/sabnzbd/queue/pause", false)]
    [InlineData("POST", "/homepage/sabnzbd/queue/pause", false)]
    [InlineData("POST", "/api/v2/homepage/ombi/requests/movie/7", false)]
    [InlineData("DELETE", "/api/v2/homepage/ombi/requests/movie/7", false)]
    [InlineData("POST", "/api/v2/homepage/overseerr/requests/movie/7", false)]
    [InlineData("POST", "/api/v2/homepage/overseerr/requests/movie/7/approve", false)]
    [InlineData("GET", "/api/v2/plugins/healthchecks/run", false)]
    // Would ask a real site when allowed.
    [InlineData("GET", "/api/v2/plugins/shuck-stop/run", false, false)]
    public async Task A_change_without_a_body_asks_again(string method, string path, bool atLock, bool tryAllowed = true)
    {
        await SaveAsync(BookmarksSettings.Section, new { pluginEnabled = true });
        await SaveAsync(ChatSettings.Section, new ChatSettings { Enabled = true });
        await SaveAsync(HealthChecksPluginSettings.Section, new HealthChecksPluginSettings { Enabled = true });
        await SaveAsync(ShuckStopSettings.Section, new ShuckStopSettings { Enabled = true });
        await WidgetAsync("sabnzbd", SabnzbdSettings.Section, new SabnzbdSettings { Url = "http://127.0.0.1:9" });
        await WidgetAsync("ombi", OmbiSettings.Section, new OmbiSettings { Url = "http://127.0.0.1:9", RequestGroupId = GroupLevels.User });
        await WidgetAsync("overseerr", SeerrSsoSettings.Section, new SeerrSsoSettings { Url = "http://127.0.0.1:9" }, SeerrSsoSettings.ApiKeySecret);
        await SaveAsync(OverseerrSettings.Section, new OverseerrSettings { RequestGroupId = GroupLevels.User });
        var (client, person) = await PersonAsync();
        using var owned = client;
        var other = Guid.NewGuid().ToString("N");
        path = await FillInAsync(path, person, other);
        var before = await StateAsync(other);

        var refused = await SendAsync(client, Request(method, path), () => SetRevokedAsync(true), atLock);

        Assert.True(refused.Status == HttpStatusCode.Unauthorized, $"{(int)refused.Status} {refused.Text}");
        Assert.Equal(before, await StateAsync(other));
        if (tryAllowed)
        {
            await SetRevokedAsync(false);
            var allowed = await SendAsync(client, Request(method, path), () => Task.CompletedTask, atLock);
            Assert.NotEqual(HttpStatusCode.Unauthorized, allowed.Status);
        }

        // Theirs, not the other one the token route ends.
        Task SetRevokedAsync(bool revoked) => _factory.UpdateAsync(db =>
            db.Sessions.Where(s => s.UserId == person.Id && s.Id != other).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, revoked)));
    }

    private async Task<string> FillInAsync(string path, User person, string otherSession)
    {
        var category = new Category { Name = Unique("made"), Image = "plex.png", CategoryId = Random.Shared.Next(1000, int.MaxValue) };
        var bookmark = new Bookmark { Name = Unique("made"), Url = "https://app.example.com", Image = "plex.png" };
        var message = new ChatMessage { Time = DateTime.UtcNow, UserId = person.Id, Username = person.Username, Text = "Hello" };
        var image = $"{Guid.NewGuid():N}.png";
        var backup = string.Empty;
        await _factory.UpdateAsync(async db =>
        {
            db.Categories.Add(category);
            db.Bookmarks.Add(bookmark);
            db.ChatMessages.Add(message);
            db.Sessions.Add(new Session { Id = otherSession, UserId = person.Id, Created = DateTime.UtcNow, LastSeen = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1) });
            await db.SaveChangesAsync(Cancel);
            backup = (await DatabaseBackups.CreateAsync(db, TimeProvider.System, Cancel)).Name;
        });
        Directory.CreateDirectory(IconFolder);
        await File.WriteAllBytesAsync(Path.Combine(IconFolder, image), [1], Cancel);
        return path.Replace("CATEGORY", category.Id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("BOOKMARK", bookmark.Id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("MESSAGE", message.Id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("IMAGE", image, StringComparison.Ordinal)
            .Replace("BACKUP", backup, StringComparison.Ordinal)
            .Replace("SESSION", CompatUserObject.PublicSessionId(otherSession).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private string IconFolder => IconFiles.Folder(_factory.Services.GetRequiredService<HomePortOptions>());

    private Task<string> StateAsync(string otherSession) => _factory.QueryAsync(async db => string.Join('|',
        await db.Categories.CountAsync(Cancel), await db.Bookmarks.CountAsync(Cancel), await db.BookmarkCategories.CountAsync(Cancel), await db.ChatMessages.CountAsync(Cancel),
        await db.Sessions.CountAsync(s => s.Id == otherSession && !s.Revoked, Cancel), DatabaseBackups.List(db).Count, Directory.GetFiles(IconFolder).Length,
        await db.AuditLog.CountAsync(a => a.Action.StartsWith("database.") || a.Action.EndsWith(".run") || a.Action.EndsWith(".run-failed"), Cancel)));

    [Theory]
    [InlineData("picture")]
    [InlineData("plex")]
    [InlineData("2fa")]
    public async Task So_does_a_form_without_fields(string what)
    {
        var (client, person) = await PersonAsync();
        using var owned = client;
        var target = await _factory.AddUserAsync(Unique("user"), GroupLevels.User);
        await _factory.UpdateAsync(async db =>
        {
            await db.Users.Where(u => u.Id == person.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Image, "plex.png"), Cancel);
            await db.Users.Where(u => u.Id == target.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpRecoveryCodes, "example"), Cancel);
        });
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PlexSsoSettings.TokenSecretName(person.Id), "example", Cancel);
        }

        var page = await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Cancel);

        var (status, text, location) = await SendAsync(client, Form(), () => SignOutAsync(person.Id), atLock: true);

        if (what == "plex")
        {
            Assert.StartsWith("/signin", location?.OriginalString, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(status == HttpStatusCode.Unauthorized, $"{(int)status} {text}");
            Assert.Contains("nothing was changed", text, StringComparison.Ordinal);
        }

        Assert.Equal("plex.png", await _factory.QueryAsync(db => db.Users.Where(u => u.Id == person.Id).Select(u => u.Image).SingleAsync(Cancel)));
        Assert.Equal("example", await _factory.QueryAsync(db => db.Users.Where(u => u.Id == target.Id).Select(u => u.TotpRecoveryCodes).SingleAsync(Cancel)));
        var secret = PlexSsoSettings.TokenSecretName(person.Id);
        Assert.True(await _factory.QueryAsync(db => db.Secrets.AnyAsync(s => s.Name == secret, Cancel)));

        await _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == person.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, false), Cancel));
        var allowed = await SendAsync(client, Form(), () => Task.CompletedTask, atLock: true);

        Assert.True(allowed.Status is HttpStatusCode.Redirect or HttpStatusCode.NoContent, $"{(int)allowed.Status} {allowed.Text}");
        Assert.Equal(what != "picture", await _factory.QueryAsync(db => db.Users.AnyAsync(u => u.Id == person.Id && u.Image == "plex.png", Cancel)));
        Assert.Equal(what != "2fa", await _factory.QueryAsync(db => db.Users.AnyAsync(u => u.Id == target.Id && u.TotpRecoveryCodes == "example", Cancel)));
        Assert.Equal(what != "plex", await _factory.QueryAsync(db => db.Secrets.AnyAsync(s => s.Name == secret, Cancel)));

        HttpRequestMessage Form()
        {
            var request = Request("POST", what switch { "picture" => "/account/picture/remove", "plex" => PlexSso.UnlinkPath, _ => TwoFactorReset.PathFor(target.Id) });
            request.Headers.Add(AdminApiAccessExtensions.AntiforgeryHeader, WebUtility.HtmlDecode(AntiforgeryToken().Match(page).Groups["value"].Value));
            return request;
        }
    }

    [Fact]
    public async Task A_picture_that_wasnt_saved_leaves_no_file()
    {
        var (client, person) = await PersonAsync();
        using var owned = client;
        var folder = _factory.Services.GetRequiredService<AvatarFiles>().Folder;
        var before = Files();
        var page = await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Cancel);
        using var request = Request("POST", AvatarEndpoints.UploadPath);
        using var picture = new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII="));
        request.Content = new MultipartFormDataContent
        {
            { new StringContent(WebUtility.HtmlDecode(AntiforgeryToken().Match(page).Groups["value"].Value)), "__RequestVerificationToken" },
            { picture, "picture", "picture.png" },
        };
        var written = 0;

        var (status, text, _) = await SendAsync(client, request, () =>
        {
            written = Files().Length - before.Length;
            return SignOutAsync(person.Id);
        }, atLock: true);

        Assert.True(status == HttpStatusCode.Unauthorized, $"{(int)status} {text}");
        Assert.Equal(1, written);
        Assert.Equal(before, Files());
        Assert.Equal(person.Image, await _factory.QueryAsync(db => db.Users.Where(u => u.Id == person.Id).Select(u => u.Image).SingleAsync(Cancel)));

        string[] Files() => Directory.Exists(folder) ? [.. Directory.GetFiles(folder).Order(StringComparer.Ordinal)] : [];
    }

    [Theory]
    [InlineData("/api/admin/v1/tabs/TAB/frame-check", null)]
    [InlineData("/api/tabs/frame-check", """{"url":"http://127.0.0.1:9","tabId":TAB}""")]
    public async Task What_a_frame_check_found_is_kept_for_somebody_still_signed_in(string path, string? body)
    {
        var (client, person) = await PersonAsync();
        using var owned = client;
        var tab = new Tab { Name = Unique("made"), Url = "http://127.0.0.1:9", Image = "plex.png" };
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(tab);
            await db.SaveChangesAsync(Cancel);
        });
        var id = tab.Id.ToString(CultureInfo.InvariantCulture);
        var page = await client.GetStringAsync(new Uri("/admin/tabs", UriKind.Relative), Cancel);
        using var request = Request("POST", path.Replace("TAB", id, StringComparison.Ordinal), body?.Replace("TAB", id, StringComparison.Ordinal));
        request.Headers.Add(AdminApiAccessExtensions.AntiforgeryHeader, WebUtility.HtmlDecode(AntiforgeryToken().Match(page).Groups["value"].Value));

        var (status, text, _) = await SendAsync(client, request, () => SignOutAsync(person.Id), atLock: true);

        Assert.True(status == HttpStatusCode.Unauthorized, $"{(int)status} {text}");
        Assert.Contains("nothing was changed", text, StringComparison.Ordinal);
    }

    /// <summary>ASP.NET Core reads these bodies itself and would answer without a word.</summary>
    [Theory]
    [InlineData("/api/plugins/chat/messages", """{"text":"Hello"}""")]
    [InlineData("/api/tabs/frame-check", """{"url":"http://127.0.0.1:9"}""")]
    public async Task A_refusal_while_the_body_is_read_says_so(string path, string body)
    {
        await SaveAsync(ChatSettings.Section, new ChatSettings { Enabled = true });
        var (client, person) = await PersonAsync();
        using var owned = client;
        fixture.Halfway = () => SignOutAsync(person.Id);

        using var response = await client.SendAsync(Request("POST", path, body), Cancel);

        Assert.Null(fixture.Halfway);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("nothing was changed", await response.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/v2/tabs")]
    [InlineData("/api/v2/categories")]
    [InlineData("/api/v2/plugins/bookmark/tabs")]
    [InlineData("/api/v2/plugins/bookmark/categories")]
    public async Task An_order_that_wasnt_saved_isnt_called_saved(string path)
    {
        await SaveAsync(BookmarksSettings.Section, new { pluginEnabled = true });
        var (client, person) = await PersonAsync();
        using var owned = client;

        var (status, text, _) = await SendAsync(client, Request("PUT", path, """[{"id":1,"order":5}]"""), () => SignOutAsync(person.Id), atLock: true);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Contains("Not Authorized", text, StringComparison.Ordinal);
        Assert.DoesNotContain("updated", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_api_key_doesnt_speak_for_a_session_behind_the_lock_screen(bool locked)
    {
        var (client, person) = await PersonAsync(GroupLevels.User);
        using var owned = client;
        await SetPasswordAsync(person.Id);
        await using var scope = _factory.Services.CreateAsyncScope();
        client.DefaultRequestHeaders.Add("Token", await scope.ServiceProvider.GetRequiredService<CompatKeys>().GenerateApiKeyAsync(Cancel));
        var created = await PostAsync(client, "/api/v2/2fa/google", new { current_password = Password });
        Assert.True(created.Status == HttpStatusCode.OK, created.Message);
        var secret = created.Data.GetProperty("secret").GetString()!;
        var code = Totp.Code(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);

        foreach (var atLock in new[] { false, true })
        {
            var body = $$"""{"type":"google","secret":"{{secret}}","code":"{{code}}"}""";
            var (status, text, _) = await SendAsync(client, Request("PUT", "/api/v2/2fa", body), () => locked ? LockScreenAsync(person.Id) : Task.CompletedTask, atLock);

            Assert.True(status == (locked ? HttpStatusCode.Unauthorized : HttpStatusCode.OK), $"{(int)status} {text}");
            var name = PasswordSignIn.TotpSecretName(person.Id);
            Assert.Equal(!locked, await _factory.QueryAsync(db => db.Secrets.AnyAsync(s => s.Name == name, Cancel)));
            if (!locked)
            {
                break;
            }

            await _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == person.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScreenLocked, false)));
        }
    }

    private Task SetPasswordAsync(int userId) => _factory.UpdateAsync(async db =>
    {
        var user = await db.Users.SingleAsync(u => u.Id == userId, Cancel);
        user.PasswordHash = UserRules.HashPassword(user, Password);
        await db.SaveChangesAsync(Cancel);
    });

    [Theory]
    [InlineData("set up")]
    [InlineData("check")]
    [InlineData("turn on")]
    [InlineData("turn off")]
    public async Task Each_step_of_two_factor_sign_in_needs_the_session_when_its_saved(string step)
    {
        var (client, person) = await PersonAsync(GroupLevels.User);
        using var owned = client;
        await SetPasswordAsync(person.Id);
        var secret = string.Empty;
        string[] recovery = [];
        if (step != "set up")
        {
            secret = (await PostAsync(client, "/api/v2/2fa/google", new { current_password = Password })).Data.GetProperty("secret").GetString()!;
        }

        var body = $$"""{"type":"google","secret":"{{secret}}","code":"{{(secret.Length > 0 ? Totp.Code(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30) : string.Empty)}}"}""";
        if (step == "turn off")
        {
            using var on = await client.SendAsync(Request("PUT", "/api/v2/2fa", body), Cancel);
            recovery = [.. System.Text.Json.JsonElement.Parse(await on.Content.ReadAsStringAsync(Cancel)).GetProperty("response").GetProperty("data").GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)];
            await _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == person.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, false), Cancel));
        }

        var before = await SecretsAsync();
        var request = step switch
        {
            "set up" => Request("POST", "/api/v2/2fa/google", $$"""{"current_password":"{{Password}}"}"""),
            "check" => Request("POST", "/api/v2/2fa", body),
            "turn on" => Request("PUT", "/api/v2/2fa", body),
            _ => Request("DELETE", "/api/v2/2fa", $$"""{"code":"{{recovery[0]}}"}"""),
        };

        var (status, text, _) = await SendAsync(client, request, () => SignOutAsync(person.Id), atLock: true);

        Assert.True(status == HttpStatusCode.Unauthorized, $"{(int)status} {text}");
        Assert.Equal(before, await SecretsAsync());

        Task<string> SecretsAsync() => _factory.QueryAsync(async db =>
        {
            var start = $"users.{person.Id.ToString(CultureInfo.InvariantCulture)}.";
            var secrets = await db.Secrets.AsNoTracking().Where(s => s.Name.StartsWith(start)).OrderBy(s => s.Name).ToListAsync(Cancel);
            return System.Text.Json.JsonSerializer.Serialize(secrets);
        });
    }

    [Theory]
    [InlineData("/homepage/ombi/manage", """{"type":"movie","id":"7","action":"delete"}""")]
    [InlineData("/homepage/jackett/download", """{"send":"example"}""")]
    [InlineData("/api/v2/homepage/jackett/download", """{"link":"example"}""")]
    public async Task A_refusal_on_a_widgets_route_isnt_the_apps_failure(string path, string body)
    {
        await WidgetAsync("ombi", OmbiSettings.Section, new OmbiSettings { Url = "http://127.0.0.1:9" });
        await WidgetAsync("jackett", "homepage.jackett", new IndexerSettings { Url = "http://127.0.0.1:9", BlackholeDownload = true });
        var (client, person) = await PersonAsync();
        using var owned = client;
        fixture.Halfway = () => SignOutAsync(person.Id);

        using var response = await client.SendAsync(Request("POST", path, body), Cancel);

        Assert.Null(fixture.Halfway);
        var text = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{(int)response.StatusCode} {text}");
        Assert.Contains(path.StartsWith("/api/v2", StringComparison.Ordinal) ? "Not Authorized" : "nothing was changed", text, StringComparison.Ordinal);
    }

    [GeneratedRegex("""<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex AntiforgeryToken();
}
