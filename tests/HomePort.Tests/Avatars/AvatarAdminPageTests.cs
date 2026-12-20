using System.Net;
using HomePort.Data;

namespace HomePort.Tests.Avatars;

public sealed class AvatarAdminPageTests : IClassFixture<AvatarFixture>
{
    private const string Path = "/admin/profiles";

    private readonly AvatarFixture _fixture;

    public AvatarAdminPageTests(AvatarFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admins_edit_the_settings_co_admins_only_read_them_and_users_are_kept_out()
    {
        using var admin = await _fixture.Factory.SignedInClientAsync(await _fixture.Factory.AddUserAsync("avatar.admin", GroupLevels.Admin));
        using var coAdmin = await _fixture.Factory.SignedInClientAsync(await _fixture.Factory.AddUserAsync("avatar.coadmin", GroupLevels.CoAdmin));
        using var user = await _fixture.Factory.SignedInClientAsync(await _fixture.Factory.AddUserAsync("avatar.user", GroupLevels.User));

        var adminPage = await admin.GetStringAsync(new Uri(Path, UriKind.Relative), Cancel);
        var coAdminPage = await coAdmin.GetStringAsync(new Uri(Path, UriKind.Relative), Cancel);
        using var denied = await user.GetAsync(new Uri(Path, UriKind.Relative), Cancel);

        Assert.Contains("Refresh directory photos now", adminPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Only admins can change these settings.", adminPage, StringComparison.Ordinal);
        Assert.Contains("Only admins can change these settings.", coAdminPage, StringComparison.Ordinal);
        Assert.DoesNotContain("Refresh directory photos now", coAdminPage, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(Path, HomePort.Web.Components.Admin.AdminNav.Items.Select(i => i.Href));
    }
}
