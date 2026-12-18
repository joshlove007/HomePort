using System.Net;
using HomePort.Data;

namespace HomePort.Tests;

public sealed class AdminPagesTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AdminPagesTests(HomePortFactory factory) => _factory = factory;

    [Theory]
    [InlineData("/admin/tabs", "Add tab")]
    [InlineData("/admin/categories", "Add category")]
    [InlineData("/admin/groups", "Add group")]
    [InlineData("/admin/users", "Add user")]
    public async Task Editor_pages_render_for_co_admins_and_are_forbidden_to_users(string path, string text)
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = $"Tab for {path}", Url = "https://x.test", Image = "dashboard-icons::plex", Enabled = true });
            db.Categories.Add(new Category { Name = $"Category for {path}", CategoryId = 100 + path.Length });
            await db.SaveChangesAsync();
        });
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"co{path.Replace('/', '-')}", GroupLevels.CoAdmin));
        using var user = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"user{path.Replace('/', '-')}", GroupLevels.User));

        using var allowed = await coAdmin.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
        using var denied = await user.GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Contains(text, await allowed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public void Editor_pages_are_in_the_admin_menu()
    {
        var links = HomePort.Web.Components.Admin.AdminNav.Items.Select(i => i.Href).ToList();

        Assert.Contains("/admin/tabs", links);
        Assert.Contains("/admin/categories", links);
        Assert.Contains("/admin/groups", links);
        Assert.Contains("/admin/users", links);
    }
}
