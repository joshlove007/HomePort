using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using HomePort.Web.Users.Avatars;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Avatars;

public sealed partial class AvatarAccountTests : IClassFixture<AvatarFixture>
{
    private readonly AvatarFixture _fixture;

    public AvatarAccountTests(AvatarFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task People_upload_their_own_picture_and_sync_keeps_it()
    {
        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings());
        var user = await _fixture.AddUserAsync("uploader");
        using var client = await _fixture.Factory.SignedInClientAsync(user);

        using var response = await UploadAsync(client, AvatarFixture.Png);

        Assert.Equal("/account/picture?result=saved", response.Headers.Location?.OriginalString);
        var image = await _fixture.ImageOfAsync(user.Id);
        Assert.Matches("^images/avatars/upload-[0-9a-f]{32}\\.png\\?v=[0-9a-f]{8}$", image);
        Assert.Equal(AvatarFixture.Png, await File.ReadAllBytesAsync(_fixture.FileFor(image), Cancel));

        _fixture.Ldap.People["uploader"] = new LdapPerson(null, null, AvatarFixture.Jpeg);
        await _fixture.UseDirectoryAsync(lookupAccount: true);
        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        Assert.Equal(image, await _fixture.ImageOfAsync(user.Id));

        using var served = await client.GetAsync(new Uri("/images/avatars/" + AvatarFiles.FileOf(image), UriKind.Relative), Cancel);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        using var anonymous = await _fixture.Factory.AnonymousClient().GetAsync(new Uri("/images/avatars/" + AvatarFiles.FileOf(image), UriKind.Relative), Cancel);
        Assert.NotEqual(HttpStatusCode.OK, anonymous.StatusCode);
    }

    [Fact]
    public async Task Uploads_must_be_small_images()
    {
        var user = await _fixture.AddUserAsync("bad.uploader");
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        var big = new byte[AvatarFiles.MaxBytes + 1];
        AvatarFixture.Png.CopyTo(big, 0);

        using var notImage = await UploadAsync(client, "<svg onload=alert(1)></svg>"u8.ToArray());
        using var cutShort = await UploadAsync(client, AvatarFixture.Jpeg[..^2]);
        using var tooBig = await UploadAsync(client, big);

        Assert.Equal("/account/picture?result=not-image", notImage.Headers.Location?.OriginalString);
        Assert.Equal("/account/picture?result=not-image", cutShort.Headers.Location?.OriginalString);
        Assert.Equal("/account/picture?result=too-big", tooBig.Headers.Location?.OriginalString);
        Assert.Null(await _fixture.ImageOfAsync(user.Id));
    }

    [Fact]
    public async Task Removing_the_picture_clears_it_and_deletes_the_file()
    {
        var user = await _fixture.AddUserAsync("remover");
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        using (await UploadAsync(client, AvatarFixture.Jpeg))
        {
        }

        var file = _fixture.FileFor(await _fixture.ImageOfAsync(user.Id));

        using var response = await PostAsync(client, AvatarEndpoints.RemovePath, []);

        Assert.Equal("/account/picture?result=removed", response.Headers.Location?.OriginalString);
        Assert.Null(await _fixture.ImageOfAsync(user.Id));
        Assert.False(File.Exists(file));
        Assert.Contains("user.avatar.remove", await _fixture.WithScopeAsync(s => Task.FromResult(s.GetRequiredService<HomePortDb>().AuditLog.Where(a => a.UserId == user.Id).Select(a => a.Action).ToList())));
    }

    [Fact]
    public async Task Clearing_the_picture_through_the_compat_api_deletes_the_old_file()
    {
        var user = await _fixture.AddUserAsync("compat.clearer");
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        using (await UploadAsync(client, AvatarFixture.Png))
        {
        }

        var first = _fixture.FileFor(await _fixture.ImageOfAsync(user.Id));

        (await CompatCalls.PutAsync(client, $"/api/v2/users/{user.Id}", new { image = "" })).AssertSuccess("User info updated");
        using (await UploadAsync(client, AvatarFixture.Jpeg))
        {
        }

        Assert.False(File.Exists(first));
        Assert.True(File.Exists(_fixture.FileFor(await _fixture.ImageOfAsync(user.Id))));
    }

    [Fact]
    public async Task The_sweep_deletes_old_files_nothing_refers_to()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_fixture.Factory.DataPath, "images", "avatars")).FullName;
        var old = DateTime.UtcNow.AddHours(-2);
        string Write(string name, DateTime written)
        {
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, AvatarFixture.Png);
            File.SetLastWriteTimeUtc(path, written);
            return path;
        }

        var orphan = Write("sweep-orphan.png", old);
        var fresh = Write("sweep-fresh.png", DateTime.UtcNow);
        var userFile = Write("sweep-user.png", old);
        var tabFile = Write("sweep-tab.png", old);
        var notAnImage = Write("sweep-notes.txt", old);
        await _fixture.AddUserAsync("sweep.user", image: "images/avatars/sweep-user.png?v=0a0b0c0d");
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Sweep tab", Url = "https://x.test", Image = "/images/avatars/sweep-tab.png", Enabled = true });
            await db.SaveChangesAsync(Cancel);
        });

        var deleted = await _fixture.WithScopeAsync(s =>
            s.GetRequiredService<AvatarFiles>().SweepOrphansAsync(s.GetRequiredService<HomePortDb>(), DateTime.UtcNow - AvatarRefreshService.SweepInterval, Cancel));

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(userFile));
        Assert.True(File.Exists(tabFile));
        Assert.True(File.Exists(notAnImage));
    }

    [Fact]
    public async Task The_admin_users_page_shows_stored_pictures()
    {
        await _fixture.AddUserAsync("listed.picture", image: "images/avatars/0a0b0c0d.png?v=12345678");
        using var admin = await _fixture.Factory.SignedInClientAsync(await _fixture.Factory.AddUserAsync("users.page.admin", GroupLevels.Admin));

        var html = await admin.GetStringAsync(new Uri("/admin/users", UriKind.Relative), Cancel);

        Assert.Contains("/images/avatars/0a0b0c0d.png?v=12345678", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Posts_without_an_antiforgery_token_or_session_are_refused()
    {
        var user = await _fixture.AddUserAsync("forged");
        using var client = await _fixture.Factory.SignedInClientAsync(user);
        using var content = new MultipartFormDataContent { { new ByteArrayContent(AvatarFixture.Png), "picture", "me.png" } };

        using var forged = await client.PostAsync(new Uri(AvatarEndpoints.UploadPath, UriKind.Relative), content, Cancel);
        using var anonymous = await _fixture.Factory.AnonymousClient().PostAsync(new Uri(AvatarEndpoints.RemovePath, UriKind.Relative), null, Cancel);

        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.DoesNotContain("result=", anonymous.Headers.Location?.OriginalString ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(anonymous.StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Found });
        Assert.Null(await _fixture.ImageOfAsync(user.Id));
    }

    [Fact]
    public async Task The_account_page_shows_the_picture()
    {
        var user = await _fixture.AddUserAsync("viewer", image: "images/avatars/0123abcd.png?v=0a0b0c0d");
        using var client = await _fixture.Factory.SignedInClientAsync(user);

        var html = await client.GetStringAsync(new Uri(AvatarEndpoints.PagePath, UriKind.Relative), Cancel);

        Assert.Contains("src=\"/images/avatars/0123abcd.png?v=0a0b0c0d\"", html, StringComparison.Ordinal);
        Assert.Contains(AvatarEndpoints.RemovePath, html, StringComparison.Ordinal);
        var hub = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Cancel);
        Assert.Contains($"href=\"{AvatarEndpoints.PagePath}\"", hub, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Uploading_or_removing_the_picture_issues_the_compat_cookie_again()
    {
        var user = await _fixture.AddUserAsync("cookie.uploader");
        using var client = await _fixture.Factory.SignedInClientAsync(user);

        using var uploaded = await UploadAsync(client, AvatarFixture.Png);
        var image = await _fixture.ImageOfAsync(user.Id);
        Assert.NotNull(image);
        Assert.Equal(image, CompatImage(uploaded).GetString());

        using var removed = await PostAsync(client, AvatarEndpoints.RemovePath, []);
        Assert.Equal(JsonValueKind.Null, CompatImage(removed).ValueKind);
    }

    [Fact]
    public async Task An_imported_organizr_session_stays_signed_in_after_an_upload()
    {
        var user = await _fixture.AddUserAsync("imported.uploader");
        var name = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetCookieNameAsync(Cancel));
        var key = await _fixture.WithScopeAsync(s => s.GetRequiredService<CompatKeys>().GetSigningKeyAsync(Cancel));
        var now = DateTimeOffset.UtcNow;
        var imported = CompatToken.Create(new CompatTokenClaims(user.Id, user.Username, null, null, "User", GroupLevels.User, null, now, now.AddDays(3)), key);
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Sessions.Add(new Session { Id = OrganizrImport.ImportedSessionId(imported), UserId = user.Id, Created = now.UtcDateTime, Expires = now.AddDays(3).UtcDateTime, LastSeen = now.UtcDateTime });
            await db.SaveChangesAsync(Cancel);
        });
        // A browser carrying only the Organizr cookie; cookies are kept by hand, the way the browser would.
        var cookies = new Dictionary<string, string> { [name] = imported };
        using var client = _fixture.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };
            request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => $"{c.Key}={c.Value}")));
            var response = await client.SendAsync(request, Cancel);
            foreach (var pair in SigninFixture.SetCookies(response).Select(header => header.Split(';')[0].Split('=', 2)))
            {
                cookies[pair[0]] = pair[1];
            }

            return response;
        }

        using var page = await SendAsync(HttpMethod.Get, AvatarEndpoints.PagePath);
        var token = WebUtility.HtmlDecode(AntiforgeryToken().Match(await page.Content.ReadAsStringAsync(Cancel)).Groups[1].Value);
        var file = new ByteArrayContent(AvatarFixture.Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { file, "picture", "me.png" } };
        using var uploaded = await SendAsync(HttpMethod.Post, AvatarEndpoints.UploadPath, form);
        using var me = await SendAsync(HttpMethod.Get, "/api/v2/token/me");

        Assert.Equal("/account/picture?result=saved", uploaded.Headers.Location?.OriginalString);
        Assert.Equal(imported, cookies[name]);
        using var json = JsonDocument.Parse(await me.Content.ReadAsStringAsync(Cancel));
        Assert.True(json.RootElement.GetProperty("response").GetProperty("data").GetProperty("loggedin").GetBoolean());
    }

    private static JsonElement CompatImage(HttpResponseMessage response)
    {
        var token = SigninFixture.FindCookie(response, CompatKeys.CookiePrefix)?.Value;
        Assert.NotNull(token);
        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[1]));
        return payload.RootElement.GetProperty("image").Clone();
    }

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] bytes)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return PostAsync(client, AvatarEndpoints.UploadPath, [(file, "picture", "me.bin")]);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, (HttpContent Content, string Name, string FileName)[] files)
    {
        var page = await client.GetStringAsync(new Uri(AvatarEndpoints.PagePath, UriKind.Relative), Cancel);
        var token = WebUtility.HtmlDecode(AntiforgeryToken().Match(page).Groups[1].Value);
        using var content = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" } };
        foreach (var (file, name, fileName) in files)
        {
            content.Add(file, name, fileName);
        }

        return await client.PostAsync(new Uri(path, UriKind.Relative), content, Cancel);
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
