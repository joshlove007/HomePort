using System.Net;
using HomePort.Data;
using HomePort.Web.Components.Portal;
using HomePort.Web.Icons;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

public sealed class IconFontsTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public IconFontsTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("fontawesome::cog", IconFont.FontAwesomeSolid, 0xF013)]
    [InlineData("fontawesome::users", IconFont.FontAwesomeSolid, 0xF0C0)]
    [InlineData("fontawesome::home", IconFont.FontAwesomeSolid, 0xF015)]
    [InlineData("materialize::speedometer", IconFont.MaterialDesign, 0xF04C5)]
    [InlineData("materialize::account-key", IconFont.MaterialDesign, 0xF000B)]
    [InlineData("materialize::account-plus", IconFont.MaterialDesign, 0xF0014)]
    [InlineData("simpleline::login", IconFont.SimpleLine, 0xE066)]
    [InlineData("themify::home", IconFont.Themify, 0xE69B)]
    [InlineData("weathericon::day-sunny", IconFont.Weather, 0xF00D)]
    public void Organizr_icon_font_references_resolve_to_bundled_glyphs(string reference, IconFont font, int codepoint)
    {
        var icon = TabIcons.Resolve(reference);

        Assert.Equal(new IconGlyph(font, char.ConvertFromUtf32(codepoint)), icon.Glyph);
        Assert.Equal(TabIcon.FallbackUrl, icon.Url);
    }

    [Theory]
    [InlineData("fontawesome::fa fa-cog", IconFont.FontAwesomeSolid, 0xF013)]
    [InlineData("fontawesome::fas fa-cog", IconFont.FontAwesomeSolid, 0xF013)]
    [InlineData("fontawesome::fa-solid fa-gear", IconFont.FontAwesomeSolid, 0xF013)]
    [InlineData("FontAwesome::FA-COG", IconFont.FontAwesomeSolid, 0xF013)]
    [InlineData("fontawesome::fa fa-cog fa-fw fa-lg", IconFont.FontAwesomeSolid, 0xF013)]
    [InlineData("fontawesome::fa-tachometer", IconFont.FontAwesomeSolid, 0xF625)]
    [InlineData("fontawesome::far fa-bell", IconFont.FontAwesomeRegular, 0xF0F3)]
    [InlineData("fontawesome::fa fa-envelope-o", IconFont.FontAwesomeRegular, 0xF0E0)]
    [InlineData("fontawesome::far fa-gear", IconFont.FontAwesomeSolid, 0xF013)]
    [InlineData("fontawesome::fab fa-github", IconFont.FontAwesomeBrands, 0xF09B)]
    [InlineData("fontawesome::github", IconFont.FontAwesomeBrands, 0xF09B)]
    [InlineData("materialize::mdi mdi-home", IconFont.MaterialDesign, 0xF02DC)]
    [InlineData("materialize::mdi-speedometer mdi-24px", IconFont.MaterialDesign, 0xF04C5)]
    [InlineData("simpleline::icon-login", IconFont.SimpleLine, 0xE066)]
    [InlineData("themify::ti-home", IconFont.Themify, 0xE69B)]
    [InlineData("weathericon::wi wi-day-sunny", IconFont.Weather, 0xF00D)]
    public void Class_style_names_old_names_and_style_prefixes_resolve(string reference, IconFont font, int codepoint) =>
        Assert.Equal(new IconGlyph(font, char.ConvertFromUtf32(codepoint)), TabIcons.Resolve(reference).Glyph);

    // Newer Font Awesome metadata reuses these v4 names for other icons; the v4 meaning must win.
    [Theory]
    [InlineData("fontawesome::fa fa-battery-2", 0xF242)]
    [InlineData("fontawesome::fa fa-battery-4", 0xF240)]
    [InlineData("fontawesome::fa fa-dashboard", 0xF625)]
    [InlineData("fontawesome::fa fa-sign-in", 0xF2F6)]
    [InlineData("fontawesome::fa fa-external-link", 0xF35D)]
    [InlineData("fontawesome::fa fa-map-marker", 0xF3C5)]
    [InlineData("fontawesome::fa fa-sort-amount-asc", 0xF884)]
    public void Font_Awesome_4_names_keep_their_v4_glyph(string reference, int codepoint) =>
        Assert.Equal(new IconGlyph(IconFont.FontAwesomeSolid, char.ConvertFromUtf32(codepoint)), TabIcons.Resolve(reference).Glyph);

    [Theory]
    [InlineData("fontawesome::not-an-icon-name")]
    [InlineData("fontawesome::")]
    [InlineData("fontawesome::fas fa-")]
    [InlineData("materialize::mdi")]
    [InlineData("simpleline::icon-")]
    [InlineData("themify::nope")]
    [InlineData("iconsoup::cog")]
    [InlineData("fontawesome::cog\"><script>alert(1)</script>")]
    [InlineData("fontawesome::fa-cog\" onmouseover=\"alert(1)")]
    [InlineData("materialize::home;color:red")]
    [InlineData("materialize::home}body{display:none")]
    public void Unknown_or_malformed_names_get_the_generic_icon(string reference) =>
        Assert.Same(TabIcon.Fallback, TabIcons.Resolve(reference));

    [Fact]
    public void Very_long_names_get_the_generic_icon() =>
        Assert.Same(TabIcon.Fallback, TabIcons.Resolve("fontawesome::" + string.Concat(Enumerable.Repeat("cog ", 60))));

    [Theory]
    [InlineData("fontawesome::cog <script>alert(1)</script>")]
    [InlineData("fontawesome::fa fa-cog style=\"background:url(x)\"")]
    [InlineData("materialize::<img src=x onerror=alert(1)> mdi-home")]
    public async Task Names_from_imported_data_never_reach_the_markup(string reference)
    {
        var html = await RenderAsync(TabIcons.Resolve(reference));

        Assert.Matches("^<span class=\"hp-icon hp-glyph hp-glyph-(fas|mdi)\" aria-hidden=\"true\">&#x[0-9A-F]+;</span>$", html);
        foreach (var piece in new[] { "script", "style", "onerror", "img", "url(" })
        {
            Assert.DoesNotContain(piece, html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Glyph_icons_render_as_decorative_text_in_the_current_color()
    {
        var html = await RenderAsync(TabIcons.Resolve("fontawesome::cog"));

        Assert.Equal("<span class=\"hp-icon hp-glyph hp-glyph-fas\" aria-hidden=\"true\">&#xF013;</span>", html);
    }

    [Fact]
    public async Task A_label_makes_the_icon_an_image_with_that_name()
    {
        var glyph = await RenderAsync(TabIcons.Resolve("materialize::speedometer"), "Speed <test>", "hp-icon-preview");
        var image = await RenderAsync(TabIcons.Resolve("plex"), "Plex");

        Assert.Equal("<span class=\"hp-icon hp-glyph hp-glyph-mdi hp-icon-preview\" role=\"img\" aria-label=\"Speed &lt;test&gt;\">&#xF04C5;</span>", glyph);
        Assert.Contains("alt=\"Plex\"", image, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Image_and_letter_icons_render_as_before()
    {
        var image = await RenderAsync(TabIcons.Resolve("fontawesome::no-such-icon"));
        var letters = await RenderAsync(TabIcons.Resolve("alphanumeric::AB"));

        Assert.StartsWith("<img class=\"hp-icon\" src=\"/icons/tab.svg\" alt=\"\"", image, StringComparison.Ordinal);
        Assert.Equal("<span class=\"hp-icon hp-icon-text\" aria-hidden=\"true\">AB</span>", letters);
    }

    [Fact]
    public void Search_finds_icons_by_current_and_older_names()
    {
        var cog = IconFonts.Search("cog", "fontawesome", 10);
        var speed = IconFonts.Search("speedometer", "materialize", 5);
        var bell = IconFonts.Search("bell", "fontawesome", 50);

        Assert.Equal("fontawesome::gear", cog[0].Reference);
        Assert.Equal(new IconGlyph(IconFont.FontAwesomeSolid, "\uF013"), cog[0].Glyph);
        Assert.Equal("materialize::speedometer", speed[0].Reference);
        Assert.Contains(bell, m => m.Reference == "fontawesome::far fa-bell" && m.Glyph.Font == IconFont.FontAwesomeRegular);
        Assert.All(IconFonts.Search("home", null, 200), m => Assert.Equal(m.Glyph, TabIcons.Resolve(m.Reference).Glyph));
    }

    [Fact]
    public void Search_needs_a_query_or_a_set_and_keeps_to_the_limit()
    {
        Assert.Empty(IconFonts.Search("  ", null, 10));
        Assert.All(IconFonts.Sets, s => Assert.Equal(5, IconFonts.Search(null, s.Name, 5).Count));
        Assert.Equal(3, IconFonts.Search("a", null, 3).Count);
    }

    [Fact]
    public async Task The_portal_shows_icon_font_glyphs_and_serves_the_fonts()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Tabs.Add(new Tab
            {
                Name = "Glyph Settings", Url = "https://settings.example.test", Type = TabType.NewWindow, Enabled = true,
                GroupId = GroupLevels.Guest, Order = 1, Image = "fontawesome::cog",
            });
            return db.SaveChangesAsync(Ct);
        });
        using var client = _factory.AnonymousClient();

        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        using var css = await client.GetAsync(new Uri("/css/icon-fonts.css", UriKind.Relative), Ct);
        using var font = await client.GetAsync(new Uri("/fonts/icons/fa-solid-900.woff2", UriKind.Relative), Ct);

        Assert.Contains("<span class=\"hp-icon hp-glyph hp-glyph-fas\" aria-hidden=\"true\">&#xF013;</span>", html, StringComparison.Ordinal);
        Assert.Contains("icon-fonts", html, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal(HttpStatusCode.OK, font.StatusCode);
        Assert.Equal("font/woff2", font.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Admin_lists_show_icon_font_glyphs()
    {
        await _factory.UpdateAsync(db =>
        {
            db.Categories.Add(new Category { Name = "Glyph Category", CategoryId = 4711, Image = "materialize::mdi mdi-speedometer" });
            return db.SaveChangesAsync(Ct);
        });
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("glyph-co-admin", GroupLevels.CoAdmin));

        var html = await coAdmin.GetStringAsync(new Uri("/admin/categories", UriKind.Relative), Ct);

        Assert.Contains("<span class=\"hp-icon hp-glyph hp-glyph-mdi\" aria-hidden=\"true\">&#xF04C5;</span>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_font_the_stylesheet_names_is_bundled()
    {
        var web = Path.Combine(RepositoryRoot(), "src", "HomePort.Web", "wwwroot");
        var css = File.ReadAllText(Path.Combine(web, "css", "icon-fonts.css"));
        var fonts = System.Text.RegularExpressions.Regex.Matches(css, "url\\(\"\\.\\./(fonts/icons/[^\"]+)\"\\)").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(7, fonts.Count);
        Assert.All(fonts, f => Assert.True(File.Exists(Path.Combine(web, f)), f));
        Assert.True(File.Exists(Path.Combine(RepositoryRoot(), "THIRD-PARTY-NOTICES.txt")));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository.");
    }

    private static async Task<string> RenderAsync(TabIcon icon, string? label = null, string? cssClass = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(TabIconView.Icon)] = icon,
                [nameof(TabIconView.Label)] = label,
                [nameof(TabIconView.Class)] = cssClass,
            });
            return (await renderer.RenderComponentAsync<TabIconView>(parameters)).ToHtmlString().Trim();
        });
    }
}
