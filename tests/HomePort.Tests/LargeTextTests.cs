using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Web.Components.Admin;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

/// <summary>
/// The admin pages on a phone and in large text (docs/development.md "Large text needs the room of a wider screen"), as far as
/// it shows without a browser: the widths in the styles, and what they take over from MudBlazor.
/// </summary>
public sealed partial class LargeTextTests
{
    private static readonly string Web = Path.Combine(RepositoryRoot(), "src", "HomePort.Web");

    // The menu becomes a drawer, and the header drops what doesn't fit, by the screen alone: MudDrawer doesn't know the text size.
    private static readonly string[] ByTheScreen = ["admin.css: @media (max-width: 599.98px)", "admin.css: @media (max-width: 379.98px)"];

    [Fact]
    public void Every_width_in_the_admin_styles_follows_the_text_size_too()
    {
        // What App.razor links for the admin pages, and what the pages there link themselves. announcements.css is the portal's too.
        var linked = Directory.EnumerateFiles(Path.Combine(Web, "Components", "Admin"), "*.razor", SearchOption.AllDirectories).Select(File.ReadAllText)
            .SelectMany(text => Link().Matches(text)).Select(link => link.Groups[1].Value)
            .Concat(["admin.css", "admin-pages.css", "admin-lists.css", "admin-access.css", "ship-lists.css", "../account.css"]).Except(["announcements.css"]).Distinct().ToList();
        Assert.True(linked.Count > 10);

        var wrong = new List<string>();
        foreach (var file in linked)
        {
            foreach (Match query in Query().Matches(File.ReadAllText(Path.Combine(Web, "wwwroot", "css", file))))
            {
                var widths = Width().Matches(query.Value).Select(width => (Side: width.Groups[1].Value, Size: decimal.Parse(width.Groups[2].Value, CultureInfo.InvariantCulture), Unit: width.Groups[3].Value)).ToHashSet();
                var name = $"{file}: {query.Value.Trim()}";
                // Wider than so many pixels and narrower than so many rem: only ever true in large text.
                var onlyLarge = widths.Any(from => from is { Side: "min", Unit: "px" } && widths.Any(to => to is { Side: "max", Unit: "rem" } && to.Size * 16 <= from.Size)) &&
                    !widths.Any(width => width is { Side: "max", Unit: "px" });
                // To the nearest pixel: 959.98px and 60rem are one place.
                if (!onlyLarge && !ByTheScreen.Contains(name) &&
                    widths.Any(width => width.Unit == "px" && !widths.Any(twin => twin.Unit == "rem" && twin.Side == width.Side && Math.Abs((twin.Size * 16) - width.Size) < 1)))
                {
                    wrong.Add(name);
                }
            }
        }

        Assert.Empty(wrong);
    }

    /// <summary>admin.css repeats MudBlazor's cards for large text, so an update that draws them in another way has to be followed there.</summary>
    [Fact]
    public async Task The_cards_that_admin_css_repeats_are_still_MudBlazors()
    {
        using var factory = new HomePortFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var css = await client.GetStringAsync("/_content/MudBlazor/MudBlazor.min.css", TestContext.Current.CancellationToken);
        var start = css.IndexOf("@media(max-width: 960px){.mud-sm-table ", StringComparison.Ordinal);

        Assert.True(start >= 0);
        var block = css[start..css.IndexOf("@media", start + 1, StringComparison.Ordinal)];
        Assert.All(
            [
                ".mud-sm-table .mud-table-body{border-top:1px solid var(--mud-palette-table-lines)}",
                ".mud-sm-table .mud-table-row{display:revert}",
                ".mud-sm-table .mud-table-row .mud-table-cell:last-child{border-bottom:1px solid var(--mud-palette-table-lines)}",
                ".mud-sm-table .mud-table-cell{display:flex;justify-content:space-between;align-items:center;border:none;padding:14px 16px;text-align:start !important}",
                ".mud-sm-table.mud-table-dense .mud-table-cell{padding:6px 16px}",
                ".mud-sm-table .mud-table-cell:before{content:attr(data-label);font-weight:500;padding-right:16px;padding-inline-end:16px;padding-inline-start:unset}",
            ], rule => Assert.Contains(rule, block, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_admin_table_turns_into_cards()
    {
        var tables = Directory.EnumerateFiles(Path.Combine(Web, "Components"), "*.razor", SearchOption.AllDirectories)
            .SelectMany(file => Table().Matches(File.ReadAllText(file)).Select(tag => $"{Path.GetFileName(file)}: {tag.Value}")).ToList();

        Assert.NotEmpty(tables);
        Assert.All(tables, table => Assert.Contains(" Breakpoint=\"Breakpoint.Sm\"", table, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("sonarr.example.com", "sonarr.|example.|com")]
    [InlineData("http://192.0.2.10:8989/app", "http://|192.|0.|2.|10:|8989/|app")]
    [InlineData("logbook:write", "logbook:|write")]
    [InlineData("wiki.example.com → 192.0.2.10:80", "wiki.|example.|com → 192.|0.|2.|10:|80")]
    [InlineData("Ends with a dot.", "Ends with a dot.")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void A_name_breaks_after_its_dots_and_loses_nothing(string? name, string parts) =>
        Assert.Equal(parts, string.Join('|', BreakableName.Parts(name)));

    /// <summary>A card spreads what a cell holds: loose pieces of an address would be pulled apart.</summary>
    [Fact]
    public async Task A_name_that_breaks_is_one_element()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<BreakableName>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(BreakableName.Value)] = "sonarr.example.com" }))).ToHtmlString());

        Assert.Equal("<span>sonarr.<wbr>example.<wbr>com<wbr></span>", html.Trim().Replace("<wbr />", "<wbr>", StringComparison.Ordinal));
    }

    [Fact]
    public void The_rows_of_a_token_card_grow_with_the_text()
    {
        var css = File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "api-tokens.css"));
        var rows = Rows().Matches(css).Select(rows => rows.Groups[1].Value).ToList();

        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.DoesNotMatch("(^|\\s)\\d+px", row));
    }

    [GeneratedRegex("grid-template-rows: ([^;]+);")]
    private static partial Regex Rows();

    /// <summary>About 30 characters fit in a field on a phone. A longer label goes above the field there, when the field says so.</summary>
    [Fact]
    public void A_field_with_a_long_label_says_so()
    {
        var fields = Directory.EnumerateFiles(Path.Combine(Web, "Components", "Admin"), "*.razor", SearchOption.AllDirectories)
            .SelectMany(file => Field().Matches(File.ReadAllText(file)).Select(tag => (File: Path.GetFileName(file), Tag: tag.Value, Label: Label().Match(tag.Value).Groups[1].Value)))
            .Where(field => field.Label.Length > 30).ToList();

        Assert.NotEmpty(fields);
        Assert.Empty(fields.Where(field => !field.Tag.Contains("hp-long-label", StringComparison.Ordinal)).Select(field => $"{field.File}: {field.Label}"));
    }

    /// <summary>AdminLayout.razor draws dialogs outside .hp-admin, and they have the same fields and links.</summary>
    [Fact]
    public void A_style_for_a_field_or_a_link_goes_for_dialogs_too() =>
        Assert.DoesNotMatch(@"(?m)^\s*\.hp-admin (:is\()?\.mud-(input|select|shrink|link)", File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "admin.css")));

    [GeneratedRegex("css/([a-z-]+\\.css)")]
    private static partial Regex Link();

    [GeneratedRegex("@(?:media|container)[^{]*")]
    private static partial Regex Query();

    [GeneratedRegex("\\((min|max)-width: ([\\d.]+)(px|rem)\\)")]
    private static partial Regex Width();

    [GeneratedRegex("<MudTable\\b[^>]*>")]
    private static partial Regex Table();

    // CopyField sees to its own label. Text in code ("@...") isn't known here.
    [GeneratedRegex("<Mud(?:TextField|NumericField|Select|Autocomplete|DatePicker|TimePicker)\\b(?:\"[^\"]*\"|[^\">])*>")]
    private static partial Regex Field();

    [GeneratedRegex("\\bLabel=\"([^\"@]*)\"")]
    private static partial Regex Label();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository root wasn't found.");
    }
}
