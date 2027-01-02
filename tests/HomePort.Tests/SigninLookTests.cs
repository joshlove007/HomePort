using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Tests.Avatars;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>The sign-in pages' own layout and the background photo admins upload on Admin > Sign-in.</summary>
public sealed partial class SigninLookTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/signin")]
    [InlineData("/signin?local=1")]
    [InlineData("/sso/plex/continue?rd=%2Fx")]
    public async Task Sign_in_pages_have_the_brand_and_card_but_no_portal_header_or_menu(string path)
    {
        using var factory = new HomePortFactory();
        using var client = factory.AnonymousClient();

        var page = await client.GetStringAsync(new Uri(path, UriKind.Relative), Cancel);

        Assert.Contains("class=\"ow-signin-page\"", page, StringComparison.Ordinal);
        Assert.Contains("homeport-logo", page, StringComparison.Ordinal);
        Assert.Contains("<span class=\"ow-signin-brand-name\">HomePort</span>", page, StringComparison.Ordinal);
        Assert.Contains("data-ow-theme=\"system\" aria-pressed=\"true\"", page, StringComparison.Ordinal);
        // One box: the theme choice is a text row under the card, never a second control floating over the page.
        Assert.Matches("</section>\\s*<div class=\"ow-signin-theme\" role=\"group\" aria-label=\"Theme\"><button type=\"button\" data-ow-theme=\"system\"[^>]*>System</button>.*?>Light</button>.*?>Dark</button></div>\\s*</main>", page);
        Assert.DoesNotContain("hp-header", page, StringComparison.Ordinal);
        Assert.DoesNotContain("hp-sidebar", page, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"hp-portal\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_password_form_is_the_only_primary_action_and_the_only_sign_in_button()
    {
        using var factory = new HomePortFactory();
        using var client = factory.AnonymousClient();

        var page = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel);

        Assert.Single(PrimaryButton().Matches(page));
        Assert.Single(SignInButton().Matches(page));
        Assert.Contains("<button type=\"submit\" class=\"hp-button\">Sign in</button>", page, StringComparison.Ordinal);
        // The form is on screen, so the cursor starts in it; the show-password button waits for signin.js.
        Assert.Matches("<input id=\"signin-username\"[^>]* autofocus", page);
        Assert.Matches("<button type=\"button\" class=\"hp-signin-reveal\"[^>]* hidden", page);
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public async Task The_portals_theme_choice_applies_to_the_sign_in_page(string theme)
    {
        using var factory = new HomePortFactory();
        using var client = factory.AnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/signin", UriKind.Relative));
        request.Headers.Add("Cookie", $"homeport_theme={theme}");

        using var response = await client.SendAsync(request, Cancel);

        var page = await response.Content.ReadAsStringAsync(Cancel);
        Assert.Contains($"class=\"ow-signin-page\" data-theme=\"{theme}\"", page, StringComparison.Ordinal);
        Assert.Contains($"data-ow-theme=\"{theme}\" aria-pressed=\"true\"", page, StringComparison.Ordinal);
        Assert.Contains("data-ow-theme=\"system\" aria-pressed=\"false\"", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_complete_jpeg_png_and_webp_images_of_at_most_8_mb_are_accepted()
    {
        Assert.Equal(".jpg", SigninBackground.Check(TestImages.Jpeg).Extension);
        Assert.Equal(".png", SigninBackground.Check(TestImages.Png).Extension);
        Assert.Equal(".webp", SigninBackground.Check(TestImages.WebpLossy).Extension);
        Assert.Null(SigninBackground.Check(TestImages.Jpeg).Error);

        Assert.Equal(SigninBackground.WrongType, SigninBackground.Check(TestImages.Gif).Error);
        Assert.Equal(SigninBackground.WrongType, SigninBackground.Check("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8).Error);
        Assert.Equal(SigninBackground.WrongType, SigninBackground.Check("just some text"u8).Error);
        Assert.Equal(SigninBackground.NotAnImage, SigninBackground.Check(TestImages.Jpeg.AsSpan(0, TestImages.Jpeg.Length / 2)).Error);
        Assert.NotNull(SigninBackground.Check([]).Error);

        var tooBig = new byte[SigninBackground.MaxBytes + 1];
        TestImages.Jpeg.CopyTo(tooBig, 0);
        Assert.Equal(SigninBackground.TooBig, SigninBackground.Check(tooBig).Error);
        Assert.Null(SigninBackground.Check(tooBig).Extension);
    }

    [Fact]
    public async Task Only_a_current_admin_can_upload_or_remove_the_background()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("bg-admin", GroupLevels.Admin);
        var coAdmin = await factory.AddUserAsync("bg-coadmin", GroupLevels.CoAdmin);
        var user = await factory.AddUserAsync("bg-user", GroupLevels.User);
        foreach (var person in new[] { admin, coAdmin, user })
        {
            (await factory.SignedInClientAsync(person)).Dispose();
        }

        Assert.Equal("Only admins can do that.", await UploadAsync(factory, coAdmin, TestImages.Jpeg));
        Assert.Equal("Only admins can do that.", await UploadAsync(factory, user, TestImages.Jpeg));
        Assert.Null(await StoredFileAsync(factory));

        Assert.Equal(SigninBackground.WrongType, await UploadAsync(factory, admin, TestImages.Gif));
        Assert.Null(await StoredFileAsync(factory));

        Assert.Null(await UploadAsync(factory, admin, TestImages.Jpeg));
        Assert.NotNull(await StoredFileAsync(factory));

        Assert.Equal("Only admins can do that.", await WithScopeAsync(factory, async (db, background) =>
            await SigninSettingsPage.RemoveBackgroundAsync(db, await CallerAsync(db, coAdmin), TimeProvider.System, background, Cancel)));
        Assert.NotNull(await StoredFileAsync(factory));

        // Nor does anybody else repair its settings.
        const string Broken = """{"file":7}""";
        await factory.UpdateAsync(db => db.Settings.Where(s => s.Name == SigninBackgroundSettings.Section).ExecuteUpdateAsync(s => s.SetProperty(x => x.Json, Broken), Cancel));
        Assert.Equal("Only admins can do that.", await UploadAsync(factory, coAdmin, TestImages.Png));
        Assert.Equal("Only admins can do that.", await WithScopeAsync(factory, async (db, background) =>
            await SigninSettingsPage.SaveBackgroundDimAsync(db, await CallerAsync(db, coAdmin), TimeProvider.System, background, 50, Cancel)));
        Assert.Equal(Broken, await WithScopeAsync(factory, (db, _) => db.Settings.Where(s => s.Name == SigninBackgroundSettings.Section).Select(s => s.Json).SingleAsync(Cancel)));

        // Demoted since the page opened: refused too.
        await factory.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.CoAdmin), Cancel));
        Assert.Equal("Only admins can do that.", await UploadAsync(factory, admin, TestImages.Png));

        var audit = await WithScopeAsync(factory, (db, _) => db.AuditLog.Where(a => a.Action == "signin.background").Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Equal(["Sign-in background uploaded"], audit);
    }

    [Fact]
    public async Task The_background_is_served_to_anonymous_visitors_under_its_content_hash_until_replaced_or_removed()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("bg-serve-admin", GroupLevels.Admin);
        (await factory.SignedInClientAsync(admin)).Dispose();
        using var anonymous = factory.AnonymousClient();

        Assert.DoesNotContain("ow-signin-backdrop", await anonymous.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel), StringComparison.Ordinal);

        Assert.Null(await UploadAsync(factory, admin, TestImages.Jpeg));
        var first = BackgroundUrl(await anonymous.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel));
        Assert.Matches("^/signin/background/[0-9a-f]{20}\\.jpg$", first);
        using (var served = await anonymous.GetAsync(new Uri(first, UriKind.Relative), Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal("image/jpeg", served.Content.Headers.ContentType?.MediaType);
            Assert.Equal("public, max-age=31536000, immutable", served.Headers.CacheControl?.ToString());
            Assert.Equal("nosniff", served.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.NotNull(served.Headers.ETag);
            Assert.Equal(TestImages.Jpeg, await served.Content.ReadAsByteArrayAsync(Cancel));
        }

        // A new photo gets a new URL at once, and the old one is gone.
        Assert.Null(await UploadAsync(factory, admin, TestImages.Png));
        var second = BackgroundUrl(await anonymous.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel));
        Assert.NotEqual(first, second);
        Assert.EndsWith(".png", second, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(new Uri(first, UriKind.Relative), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(new Uri(second, UriKind.Relative), Cancel)).StatusCode);
        Assert.Single(Directory.GetFiles(Path.Combine(factory.DataPath, "images", "signin")));

        // Nothing else in the data folder is reachable through the route.
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(new Uri("/signin/background/homeport.db", UriKind.Relative), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(new Uri("/signin/background/..%2Fhomeport.db", UriKind.Relative), Cancel)).StatusCode);

        Assert.Null(await WithScopeAsync(factory, async (db, background) =>
            await SigninSettingsPage.RemoveBackgroundAsync(db, await CallerAsync(db, admin), TimeProvider.System, background, Cancel)));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(new Uri(second, UriKind.Relative), Cancel)).StatusCode);
        Assert.DoesNotContain("ow-signin-backdrop", await anonymous.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(Path.Combine(factory.DataPath, "images", "signin")));
    }

    [Fact]
    public async Task Only_an_admin_changes_the_dim_strength_within_its_range_and_each_change_is_audited()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("bg-dim-admin", GroupLevels.Admin);
        var coAdmin = await factory.AddUserAsync("bg-dim-coadmin", GroupLevels.CoAdmin);
        (await factory.SignedInClientAsync(admin)).Dispose();
        (await factory.SignedInClientAsync(coAdmin)).Dispose();
        Assert.Null(await UploadAsync(factory, admin, TestImages.Jpeg));

        Assert.Equal("Only admins can do that.", await SaveDimAsync(factory, coAdmin, 60));
        Assert.Null(await SaveDimAsync(factory, admin, 95));
        // Saving the page again without moving the slider changes nothing and isn't audited again.
        Assert.Null(await SaveDimAsync(factory, admin, 80));
        using var anonymous = factory.AnonymousClient();

        var page = await anonymous.GetStringAsync(new Uri("/signin", UriKind.Relative), Cancel);

        Assert.Contains("ow-signin-page ow-signin-photo", page, StringComparison.Ordinal);
        Assert.Contains("--ow-signin-dim: 0.80;", page, StringComparison.Ordinal);
        var audit = await WithScopeAsync(factory, (db, _) => db.AuditLog.Where(a => a.Action == "signin.background").OrderBy(a => a.Id).Select(a => a.Detail).ToListAsync(Cancel));
        Assert.Equal(["Sign-in background uploaded", "Sign-in background dim: 45% -> 80%"], audit);
    }

    [Fact]
    public async Task Concurrent_uploads_and_dim_saves_never_leave_the_settings_pointing_at_a_deleted_photo()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("bg-race-admin", GroupLevels.Admin);
        (await factory.SignedInClientAsync(admin)).Dispose();
        byte[][] photos = [TestImages.Jpeg, TestImages.OtherJpeg, TestImages.Png, TestImages.WebpLossy];

        // Each call has its own scope (its own database context), like two admins on two pages.
        await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => i % 2 == 0
            ? UploadAsync(factory, admin, photos[i / 2 % photos.Length])
            : SaveDimAsync(factory, admin, 20 + (i * 5 % 60)))));

        var file = await StoredFileAsync(factory);
        Assert.NotNull(file);
        Assert.Equal([file], Directory.GetFiles(Path.Combine(factory.DataPath, "images", "signin")).Select(Path.GetFileName));
        using var anonymous = factory.AnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(new Uri(SigninBackground.UrlPrefix + file, UriKind.Relative), Cancel)).StatusCode);
    }

    [Fact]
    public async Task Re_uploading_the_current_photo_leaves_its_file_alone_and_repairs_a_damaged_one()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("bg-again-admin", GroupLevels.Admin);
        (await factory.SignedInClientAsync(admin)).Dispose();
        Assert.Null(await UploadAsync(factory, admin, TestImages.Jpeg));
        var folder = Path.Combine(factory.DataPath, "images", "signin");
        var path = Path.Combine(folder, (await StoredFileAsync(factory))!);
        var marker = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, marker);

        // The same photo again: the file visitors may be downloading right now isn't rewritten.
        Assert.Null(await UploadAsync(factory, admin, TestImages.Jpeg));
        Assert.Equal(marker, File.GetLastWriteTimeUtc(path));

        // A cut-off copy under the same name is replaced whole.
        await File.WriteAllBytesAsync(path, TestImages.Jpeg.AsMemory(0, 10), Cancel);
        Assert.Null(await UploadAsync(factory, admin, TestImages.Jpeg));
        Assert.Equal(TestImages.Jpeg, await File.ReadAllBytesAsync(path, Cancel));
        Assert.Equal([path], Directory.GetFiles(folder));
    }

    [Fact]
    public async Task A_photo_whose_file_is_gone_answers_404()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("bg-gone-admin", GroupLevels.Admin);
        (await factory.SignedInClientAsync(admin)).Dispose();
        Assert.Null(await UploadAsync(factory, admin, TestImages.Png));
        var file = (await StoredFileAsync(factory))!;
        File.Delete(Path.Combine(factory.DataPath, "images", "signin", file));
        using var anonymous = factory.AnonymousClient();

        using var response = await anonymous.GetAsync(new Uri(SigninBackground.UrlPrefix + file, UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static Task<string?> SaveDimAsync(HomePortFactory factory, User caller, int dim) =>
        WithScopeAsync(factory, async (db, background) =>
            await SigninSettingsPage.SaveBackgroundDimAsync(db, await CallerAsync(db, caller), TimeProvider.System, background, dim, Cancel));
    private static Task<string?> UploadAsync(HomePortFactory factory, User caller, byte[] bytes) =>
        WithScopeAsync(factory, async (db, background) =>
            await SigninSettingsPage.SaveBackgroundAsync(db, await CallerAsync(db, caller), TimeProvider.System, background, bytes, Cancel));

    private static Task<string?> StoredFileAsync(HomePortFactory factory) =>
        WithScopeAsync(factory, async (_, background) => (await background.GetSettingsAsync(Cancel)).File);

    private static string BackgroundUrl(string page) => WebUtility.HtmlDecode(BackdropUrl().Match(page).Groups[1].Value);

    private static async Task<CurrentUser> CallerAsync(HomePortDb db, User user) =>
        new(user.Id, user.Username, user.GroupId, await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).FirstAsync(Cancel));

    private static async Task<T> WithScopeAsync<T>(HomePortFactory factory, Func<HomePortDb, SigninBackground, Task<T>> action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider.GetRequiredService<SigninBackground>());
    }

    [GeneratedRegex("class=\"hp-button[\" ]")]
    private static partial Regex PrimaryButton();

    [GeneratedRegex(">\\s*Sign in\\s*</(a|button)>")]
    private static partial Regex SignInButton();

    [GeneratedRegex("class=\"ow-signin-backdrop\" style=\"background-image: url\\((?:'|&#x27;)(/signin/background/[0-9a-z.]+)")]
    private static partial Regex BackdropUrl();
}
