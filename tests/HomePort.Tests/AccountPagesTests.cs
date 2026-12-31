using System.Globalization;
using System.Net;
using HomePort.Data;
using OwnWaters.UI.Controls;
using HomePort.Web.Users;
using HomePort.Web.Users.Avatars;

namespace HomePort.Tests;

/// <summary>The account area's frame and sessions page, and the shared drop zone on the pages that take files.</summary>
public sealed class AccountPagesTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AccountPagesTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("127.0.0.1", "This computer")]
    [InlineData("::1", "This computer")]
    [InlineData("::ffff:192.168.1.20", "Your local network")]
    [InlineData("10.1.2.3", "Your local network")]
    [InlineData("fd12:3456::1", "Your local network")]
    [InlineData("203.0.113.57", "203.0.113.0/24")]
    [InlineData(null, "Unknown network")]
    public void Sessions_say_where_they_are_in_words(string? address, string expected) =>
        Assert.Equal(expected, SessionDisplay.Place(address));

    [Fact]
    public async Task The_sections_menu_marks_the_current_one_and_profile_shows_how_you_sign_in()
    {
        var user = await _factory.AddUserAsync("account-frame", GroupLevels.User);
        await _factory.UpdateAsync(async db =>
        {
            var saved = await db.Users.FindAsync([user.Id], Ct);
            saved!.Email = "frame@example.test";
            saved.PasswordHash = HomePort.Web.Auth.LocalPasswords.Hash(saved, "Frame-password-1");
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(user);

        var profile = await client.GetStringAsync(new Uri("/account", UriKind.Relative), Ct);
        var picture = await client.GetStringAsync(new Uri(AvatarEndpoints.PagePath, UriKind.Relative), Ct);

        foreach (var href in new[] { "/account", "/account/security", "/account/sessions", "/account/preferences" })
        {
            Assert.Contains($"<a href=\"{href}\"", profile, StringComparison.Ordinal);
        }

        Assert.Contains("<a href=\"/account\" aria-current=\"page\"", profile, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/account\" aria-current=\"page\"", picture, StringComparison.Ordinal);
        Assert.Contains("<h1 id=\"profile-name\">account-frame</h1>", profile, StringComparison.Ordinal);
        Assert.Contains("frame@example.test", profile, StringComparison.Ordinal);
        Assert.Contains("</svg> Password</li>", profile, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_list_this_device_first_as_active_now()
    {
        var user = await _factory.AddUserAsync("account-sessions", GroupLevels.User);
        await _factory.UpdateAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session
            {
                Id = "account-sessions-phone", UserId = user.Id, Created = now.AddDays(-3), Expires = now.AddDays(4), LastSeen = now.AddHours(-2),
                IpAddress = "192.168.1.30", UserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1",
            });
            await db.SaveChangesAsync(Ct);
        });
        using var client = await _factory.SignedInClientAsync(user);

        var html = await client.GetStringAsync(new Uri("/account/sessions", UriKind.Relative), Ct);

        var thisDevice = html.IndexOf(">This device<", StringComparison.Ordinal);
        var phone = html.IndexOf("Safari on iOS", StringComparison.Ordinal);
        Assert.InRange(thisDevice, 0, phone);
        Assert.Contains("Active now", html, StringComparison.Ordinal);
        Assert.Contains("Last active <time datetime=\"", html, StringComparison.Ordinal);
        Assert.Contains(">2 hours ago</time>", html, StringComparison.Ordinal);
        Assert.Contains("Your local network", html, StringComparison.Ordinal);
        Assert.Contains(">Sign out other sessions</button>", html, StringComparison.Ordinal);
        Assert.Equal(1, Count(html, "Sign out other sessions"));
    }

    [Fact]
    public async Task Signing_out_other_sessions_is_only_offered_when_there_are_any()
    {
        var user = await _factory.AddUserAsync("account-one-session", GroupLevels.User);
        using var client = await _factory.SignedInClientAsync(user);
        var path = new Uri("/account/sessions", UriKind.Relative);

        Assert.DoesNotContain("Sign out other sessions", await client.GetStringAsync(path, Ct), StringComparison.Ordinal);

        // One from Organizr that ran out isn't listed, but a re-import could bring it back.
        await _factory.UpdateAsync(async db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session
            {
                Id = HomePort.Import.OrganizrImport.ImportedSessionPrefix + "ran-out", UserId = user.Id, Created = now.AddDays(-9), Expires = now.AddDays(-1), LastSeen = now.AddDays(-2),
            });
            await db.SaveChangesAsync(Ct);
        });

        Assert.Contains("Sign out other sessions", await client.GetStringAsync(path, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task This_device_is_listed_even_behind_more_recently_used_sessions_than_the_list_shows()
    {
        var user = await _factory.AddUserAsync("account-many-sessions", GroupLevels.User);
        using var client = await _factory.SignedInClientAsync(user);
        await _factory.UpdateAsync(async db =>
        {
            var now = DateTime.UtcNow;
            for (var i = 0; i < SessionConsole.MaxListed; i++)
            {
                db.Sessions.Add(new Session
                {
                    Id = $"account-many-{i}", UserId = user.Id, Created = now.AddDays(-1), Expires = now.AddDays(4), LastSeen = now.AddHours(1),
                    IpAddress = "192.168.1.30", UserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1",
                });
            }

            await db.SaveChangesAsync(Ct);
        });

        var html = await client.GetStringAsync(new Uri("/account/sessions", UriKind.Relative), Ct);

        var thisDevice = html.IndexOf(">This device<", StringComparison.Ordinal);
        Assert.InRange(thisDevice, 0, html.IndexOf("Safari on iOS", StringComparison.Ordinal));
        Assert.Equal(SessionConsole.MaxListed, Count(html, "class=\"hp-session\""));
    }

    [Fact]
    public async Task The_profile_picture_upload_is_a_drop_zone_in_a_plain_form()
    {
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("account-dropper", GroupLevels.User));

        var html = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri(AvatarEndpoints.PagePath, UriKind.Relative), Ct));

        Assert.Contains("<div class=\"ow-dropzone\" data-ow-dropzone=\"\"", html, StringComparison.Ordinal);
        Assert.Contains("<input type=\"file\" id=\"avatar-picture\" name=\"picture\" class=\"ow-dropzone-input\" accept=\"image/jpeg,image/png,image/gif,image/webp\" required", html, StringComparison.Ordinal);
        Assert.Contains($"data-max-bytes=\"{AvatarFiles.MaxBytes.ToString(CultureInfo.InvariantCulture)}\"", html, StringComparison.Ordinal);
        Assert.Contains("<label for=\"avatar-picture\" class=\"ow-dropzone-face\">", html, StringComparison.Ordinal);
        Assert.Contains("Drop a picture here or <span class=\"ow-dropzone-browse\">browse</span>", html, StringComparison.Ordinal);
        Assert.Contains("JPEG, PNG, GIF or WebP, up to 5 MB", html, StringComparison.Ordinal);
        Assert.Contains("data-preview=\"avatar-preview\"", html, StringComparison.Ordinal);
        Assert.Contains("_content/OwnWaters.UI/ownwaters-dropzone.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_organizr_import_and_the_sign_in_background_take_files_in_drop_zones()
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("account-drop-admin", GroupLevels.Admin));

        var import = WebUtility.HtmlDecode(await admin.GetStringAsync(new Uri("/admin/import", UriKind.Relative), Ct));
        var signin = WebUtility.HtmlDecode(await admin.GetStringAsync(new Uri("/admin/signin", UriKind.Relative), Ct));

        Assert.Contains("<label for=\"import-database\" class=\"ow-dropzone-face\">", import, StringComparison.Ordinal);
        Assert.Contains("Drop organizr.db here or", import, StringComparison.Ordinal);
        Assert.Contains(".db, .sqlite or .sqlite3, up to 256 MB", import, StringComparison.Ordinal);
        Assert.Contains("<label for=\"import-config\" class=\"ow-dropzone-face\">", import, StringComparison.Ordinal);
        Assert.Contains("Drop config.php here or", import, StringComparison.Ordinal);
        Assert.Contains("<label for=\"signin-background\" class=\"ow-dropzone-face\">", signin, StringComparison.Ordinal);
        Assert.Contains("JPEG, PNG or WebP, up to 8 MB", signin, StringComparison.Ordinal);
        foreach (var page in new[] { import, signin })
        {
            // Interactive pages use Blazor's InputFile, not the static page script.
            Assert.Contains("class=\"ow-dropzone-input\"", page, StringComparison.Ordinal);
            Assert.DoesNotContain("data-ow-dropzone=", page, StringComparison.Ordinal);
            Assert.Contains("_content/OwnWaters.UI/ownwaters-dropzone.", page, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(512, "512 bytes")]
    [InlineData(839_680, "820 KB")]
    [InlineData(4_718_592, "4.5 MB")]
    [InlineData(268_435_456, "256 MB")]
    public void Drop_zone_sizes_read_like_the_limits(long bytes, string expected) =>
        Assert.Equal(expected, DropZone.FormatSize(bytes));

    [Theory]
    [InlineData(".db,.sqlite", "organizr.DB", "", true)]
    [InlineData(".php", "config.txt", "text/plain", false)]
    [InlineData("image/*", "me.heic", "image/heic", true)]
    [InlineData("image/jpeg,image/png", "me.gif", "image/gif", false)]
    public void Drop_zone_type_hints_read_accept_like_browsers(string accept, string name, string type, bool expected) =>
        Assert.Equal(expected, DropZone.Accepts(accept, name, type));

    private static int Count(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
