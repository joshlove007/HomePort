using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Icons;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class AdminRulesTests
{
    [Fact]
    public async Task The_last_admin_cant_be_demoted_disabled_or_deleted()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("only-admin", GroupLevels.Admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        // Someone at admin level who isn't that user, as an API key caller will be.
        var caller = new CurrentUser(null, "api", GroupLevels.Admin, null);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("Cannot remove the last admin", (await UserRules.CheckGroupChangeAsync(db, caller, admin, GroupLevels.User, ct))?.Message);
        Assert.Equal("Cannot disable or lock the last admin", (await UserRules.CheckDisableAsync(db, caller, admin, ct))?.Message);
        Assert.Equal("Cannot delete the last admin", (await UserRules.CheckDeleteAsync(db, caller, admin, ct))?.Message);

        await factory.AddUserAsync("second-admin", GroupLevels.Admin);
        Assert.Null(await UserRules.CheckGroupChangeAsync(db, caller, admin, GroupLevels.User, ct));
        Assert.Null(await UserRules.CheckDeleteAsync(db, caller, admin, ct));
    }

    [Fact]
    public async Task A_new_account_records_the_group_it_starts_in_so_a_new_admin_stands_out()
    {
        using var factory = new HomePortFactory();
        var ct = TestContext.Current.CancellationToken;
        var caller = new CurrentUser(null, "api", GroupLevels.Admin, null);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();

        Assert.Null(await UserFormSave.CreateAsync(db, caller, new UserForm { Username = "new-root", Password = "a-good-password", GroupId = GroupLevels.Admin }, TimeProvider.System, 8, ct));
        Assert.Null(await UserFormSave.CreateAsync(db, caller, new UserForm { Username = "new-kid", Password = "a-good-password", GroupId = GroupLevels.User }, TimeProvider.System, 8, ct));

        var created = await db.AuditLog.Where(a => a.Action == "user.create").OrderBy(a => a.Id).Select(a => a.Detail!).ToListAsync(ct);
        Assert.EndsWith("; in group 0", created[0], StringComparison.Ordinal);
        Assert.EndsWith("; in group 4", created[1], StringComparison.Ordinal);
        Assert.True(HomePort.Web.Admin.Overview.ActivityText.StandsAlone("user.create", created[0]));
        Assert.False(HomePort.Web.Admin.Overview.ActivityText.StandsAlone("user.create", created[1]));
    }

    [Fact]
    public async Task Nobody_disables_or_deletes_themself()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("me", GroupLevels.Admin);
        await factory.AddUserAsync("other-admin", GroupLevels.Admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var self = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, "sid");
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("Cannot disable or lock your own user", (await UserRules.CheckDisableAsync(db, self, admin, ct))?.Message);
        Assert.Equal("Cannot delete your own user", (await UserRules.CheckDeleteAsync(db, self, admin, ct))?.Message);
        Assert.Equal("Cannot change your own group_id", (await UserRules.CheckGroupChangeAsync(db, self, admin, GroupLevels.CoAdmin, ct))?.Message);
    }

    [Fact]
    public async Task An_open_admin_page_stops_working_once_its_session_is_revoked_or_expired()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("page-admin", GroupLevels.CoAdmin);
        using var client = await factory.SignedInClientAsync(admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var session = db.Sessions.Single(s => s.UserId == admin.Id);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.CoAdmin, session.Id);
        var now = DateTime.UtcNow;
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(caller, await AdminPage.ResolveCallerAsync(db, caller, now, ct));
        Assert.Null(await AdminPage.ResolveCallerAsync(db, caller, session.Expires.AddSeconds(1), ct));
        Assert.Null(await AdminPage.ResolveCallerAsync(db, caller with { SessionId = null }, now, ct));

        await UserRules.RevokeSessionsAsync(db, admin.Id, DateTime.UtcNow, ct);
        Assert.Null(await AdminPage.ResolveCallerAsync(db, caller, now, ct));
    }

    [Fact]
    public async Task A_refused_change_rolls_back_everything_it_wrote()
    {
        using var factory = new HomePortFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var ct = TestContext.Current.CancellationToken;

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            await db.Groups.Where(g => g.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(g => g.IsDefault, false), ct);
            return new AdminError(409, "refused");
        }, ct);

        Assert.Equal("refused", error?.Message);
        Assert.Equal(GroupLevels.User, db.Groups.AsNoTracking().Single(g => g.IsDefault).Id);
    }
    [Fact]
    public async Task Icon_uploads_need_an_active_co_admin_session()
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("uploader", GroupLevels.CoAdmin);
        using var client = await factory.SignedInClientAsync(admin);
        var options = factory.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.CoAdmin, db.Sessions.Single(s => s.UserId == admin.Id).Id);
        var ct = TestContext.Current.CancellationToken;
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];

        using (var upload = new MemoryStream(png))
        {
            var (reference, error) = await AdminPage.UploadIconAsync(db, caller, DateTime.UtcNow, options, upload, ct);
            Assert.Null(error);
            Assert.NotNull(reference);
        }

        await UserRules.RevokeSessionsAsync(db, admin.Id, DateTime.UtcNow, ct);
        using (var upload = new MemoryStream(png))
        {
            var (reference, error) = await AdminPage.UploadIconAsync(db, caller, DateTime.UtcNow, options, upload, ct);
            Assert.Null(reference);
            Assert.Equal("Not Authorized", error?.Message);
        }

        Assert.Single(Directory.GetFiles(IconFiles.Folder(options)));
    }
    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, ".png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, ".jpg")]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50 }, ".webp")]
    [InlineData(new byte[] { 0x3C, 0x73, 0x76, 0x67 }, null)]
    public void Uploads_are_recognised_by_their_bytes(byte[] bytes, string? extension) =>
        Assert.Equal(extension, IconFiles.Sniff(bytes));

    [Fact]
    public async Task Uploads_are_served_by_the_portal_at_the_url_their_reference_resolves_to()
    {
        using var factory = new HomePortFactory();
        var options = factory.Services.GetRequiredService<HomePort.Web.Hosting.HomePortOptions>();
        byte[] image = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        using var png = new MemoryStream(image);
        using var svg = new MemoryStream("<svg onload=alert(1)>"u8.ToArray());

        var reference = await IconFiles.SaveAsync(options, png, TestContext.Current.CancellationToken);
        var url = HomePort.Web.Tabs.TabIcons.Resolve(reference).Url;
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("viewer", GroupLevels.User));
        using var response = await client.GetAsync(new Uri(url!, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Matches("^images/tabs/[0-9a-f]{32}\\.png$", reference);
        Assert.Equal("/" + reference, url);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(image, await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Null(await IconFiles.SaveAsync(options, svg, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("Plex", "dashboard-icons::plex")]
    [InlineData("home-assistant", "dashboard-icons::home-assistant")]
    [InlineData("../etc", null)]
    [InlineData("", null)]
    public void Dashboard_icon_names_become_references(string name, string? reference) =>
        Assert.Equal(reference, IconFiles.DashboardIconReference(name));
}
