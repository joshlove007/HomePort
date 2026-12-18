using HomePort.Data;
using HomePort.Web.Gate;
using HomePort.Web.Plugins.Speedtest;

namespace HomePort.Tests;

/// <summary>Admin pages with nothing to list show the shared empty state, not an info alert.</summary>
public sealed class EmptyStateTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public EmptyStateTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/admin/gate", "No apps are gated yet.")]
    [InlineData("/admin/forward-auth", "No hosts are behind forward auth yet.")]
    [InlineData("/admin/plugins/bookmarks", "No bookmarks yet.")]
    [InlineData("/admin/plugins/bookmarks", "There&#x27;s no Bookmarks tab yet.")]
    [InlineData("/admin/plugins/speedtest", "No one has run a speed test yet.")]
    public async Task Empty_admin_pages_show_the_empty_state(string path, string sentence)
    {
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync($"empty{path.Replace('/', '-')}{sentence.Length}", GroupLevels.Admin));

        var html = await admin.GetStringAsync(new Uri(path, UriKind.Relative), Cancel);

        Assert.Contains("data-hp-empty", html, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"hp-empty-text\">{sentence}", html, StringComparison.Ordinal);
        Assert.DoesNotContain("mud-alert-text-info", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, GroupLevels.CoAdmin, GroupLevels.CoAdmin, true)]
    [InlineData(true, GroupLevels.Admin, GroupLevels.CoAdmin, false)]
    [InlineData(false, GroupLevels.CoAdmin, GroupLevels.Admin, false)]
    public async Task Speed_test_offers_run_a_test_only_when_the_saved_settings_let_the_caller_in(bool enabled, int menuGroupId, int callerGroup, bool shown)
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System)
            .SaveAsync(SpeedtestSettings.Section, new SpeedtestSettings { Enabled = enabled, MenuGroupId = menuGroupId }, Cancel));
        using var caller = await factory.SignedInClientAsync(await factory.AddUserAsync("empty-speedtest", callerGroup));

        var html = await caller.GetStringAsync(new Uri("/admin/plugins/speedtest", UriKind.Relative), Cancel);

        Assert.Contains("No one has run a speed test yet.", html, StringComparison.Ordinal);
        Assert.Equal(shown, html.Contains("Run a test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Forward_auth_drops_the_empty_state_once_hosts_are_saved()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { Hosts = ["sonarr.example.test"] }, Cancel));
        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync("empty-forward-auth-hosts", GroupLevels.Admin));

        var html = await admin.GetStringAsync(new Uri("/admin/forward-auth", UriKind.Relative), Cancel);

        Assert.DoesNotContain("data-hp-empty", html, StringComparison.Ordinal);
        Assert.Contains("sonarr.example.test", html, StringComparison.Ordinal);
    }
}
