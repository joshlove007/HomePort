using HomePort.Web.Dock;

namespace HomePort.Tests.Dock;

public sealed class DockRulesTests
{
    private const string App = "https://ship.example.test";

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/me", "/me")]
    [InlineData("/people?q=ann%20lee", "/people?q=ann%20lee")]
    [InlineData("/page#section", "/page")]
    [InlineData("/a/../b", "/b")]
    public void A_good_path_comes_back_resolved_without_its_fragment(string path, string expected) =>
        Assert.Equal(expected, DockRules.Path(path, App));

    [Theory]
    [InlineData("")]
    [InlineData("me")]
    [InlineData("//evil.example/page")]
    [InlineData("/\\evil.example")]
    [InlineData("/\t/evil.example")]
    [InlineData("/\n/evil.example")]
    [InlineData("/with space")]
    [InlineData("/back\\slash")]
    [InlineData("/del\u007f")]
    [InlineData("/a/..//other.example/page")]
    [InlineData("https://ship.example.test/me")]
    [InlineData("javascript:alert(1)")]
    public void Paths_that_could_leave_the_app_are_refused(string path) => Assert.Null(DockRules.Path(path, App));

    [Theory]
    [InlineData("https://ship.example.test/me", "https://ship.example.test/me?dock_standalone=1")]
    [InlineData("https://SHIP.example.test:443/", "https://SHIP.example.test:443/?dock_standalone=1")]
    [InlineData("https://ship.example.test:8443/", "https://ship.example.test:8443/")]
    [InlineData("http://ship.example.test/", "http://ship.example.test/")]
    [InlineData("https://other.example.test/", "https://other.example.test/")]
    [InlineData("/signin/recover", "/signin/recover")]
    [InlineData(null, null)]
    public void Only_a_link_to_a_docked_apps_origin_says_its_outside_the_tab(string? url, string? expected) =>
        Assert.Equal(expected, new DockApps { Apps = { [1] = new() { Origin = App } } }.Outside(url));

    [Theory]
    [InlineData("/ship", true)]
    [InlineData("/ship/", true)]
    [InlineData("/ship/people?q=a#top", true)]
    [InlineData("/ship?q=a", true)]
    [InlineData("/shipping", false)]
    [InlineData("/files/report.pdf", false)]
    [InlineData("/ship/../files", false)]
    [InlineData("/", false)]
    public void Another_app_on_the_same_origin_isnt_the_docked_one(string path, bool docked)
    {
        var apps = new DockApps { Apps = { [1] = new() { Origin = App, ManifestBase = App + "/ship/" } } };

        Assert.Equal(docked, apps.Outside(App + path)!.Contains("dock_standalone=1", StringComparison.Ordinal));
        // An app at the root has the whole origin.
        apps.Apps[1].ManifestBase = App + "/";
        Assert.Contains("dock_standalone=1", apps.Outside(App + path), StringComparison.Ordinal);
    }

    [Fact]
    public void Paths_are_limited_to_2048_characters()
    {
        Assert.NotNull(DockRules.Path("/" + new string('a', 2047), App));
        Assert.Null(DockRules.Path("/" + new string('a', 2048), App));
    }

    [Theory]
    [InlineData("  My   profile ", "My profile")]
    [InlineData("SHIP \u202enimdA", "SHIP nimdA")]
    [InlineData("Zero\u200bwidth\ufeff", "Zerowidth")]
    [InlineData("Tab\tand\u0085line", "Tab andline")]
    [InlineData("a\nb\r\nc", "a b c")]
    [InlineData("Bell\u0007and\u000bform\u000cfeed", "Bellandformfeed")]
    [InlineData("Isolate\u2066d\u2069", "Isolated")]
    public void Text_turns_line_breaks_into_spaces_and_loses_other_control_bidi_and_zero_width_characters(string raw, string expected) =>
        Assert.Equal(expected, DockRules.Text(raw, 40));

    [Fact]
    public void Text_that_ends_up_empty_or_too_long_is_dropped()
    {
        Assert.Null(DockRules.Text("\u200b\u202e  ", 40));
        Assert.Null(DockRules.Text(new string('x', 41), 40));
        Assert.Equal("😀😀", DockRules.Text("😀😀", 2));
    }

    [Theory]
    [InlineData("https://ship.example.test/", "https://ship.example.test/?dock_standalone=1")]
    [InlineData("https://ship.example.test/people?q=ann", "https://ship.example.test/people?q=ann&dock_standalone=1")]
    [InlineData("https://ship.example.test/people?#top", "https://ship.example.test/people?&dock_standalone=1#top")]
    [InlineData("https://ship.example.test/#a?b", "https://ship.example.test/?dock_standalone=1#a?b")]
    [InlineData("https://ship.example.test/?dock_standalone=1", "https://ship.example.test/?dock_standalone=1")]
    [InlineData("https://ship.example.test/?q=dock_standalone=1", "https://ship.example.test/?q=dock_standalone=1&dock_standalone=1")]
    public void An_address_opened_outside_the_tab_says_so_once(string url, string expected) => Assert.Equal(expected, DockRules.Standalone(url));

    [Theory]
    [InlineData("theme", true)]
    [InlineData("io.github.ship", true)]
    [InlineData("Theme", false)]
    [InlineData("-theme", false)]
    [InlineData("", false)]
    public void Tokens_are_lowercase_words(string value, bool valid) => Assert.Equal(valid, DockRules.IsToken(value));
}
