using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Users.Avatars;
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
        using var tooBig = await UploadAsync(client, big);

        Assert.Equal("/account/picture?result=not-image", notImage.Headers.Location?.OriginalString);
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
