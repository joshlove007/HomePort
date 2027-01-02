using System.Text.RegularExpressions;

namespace HomePort.Tests;

/// <summary>
/// The lists that are put in order by dragging. MudBlazor covers the top of the first row with an invisible strip for dropping
/// in first place; admin.css lets clicks through it except during a drag, which it knows from the dragged row's class.
/// </summary>
public sealed partial class AdminDragTests
{
    private static readonly string Web = Path.Combine(RepositoryRoot(), "src", "HomePort.Web");

    [Fact]
    public void Clicks_reach_the_first_row_unless_something_is_dragged()
    {
        var css = File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "admin.css"));

        Assert.Matches(@"\.mud-drop-container:not\(:has\(\.hp-dragging\)\) \.mud-drop-item-preview-start \{\s*pointer-events: none;\s*\}", css);
    }

    [Fact]
    public void The_strips_and_lists_stay_where_they_are_when_a_finger_drags()
    {
        var css = File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "admin.css"));

        // MudBlazor sets both as inline styles when a touch starts, so only !important wins.
        Assert.Matches(@"\n\.mud-drop-zone \{\s*position: relative !important;\s*\}", css);
        Assert.Matches(@"\n\.mud-drop-item-preview-start \{\s*position: absolute !important;\s*\}", css);
    }

    [Fact]
    public void Every_list_marks_the_dragged_row_so_first_place_takes_the_drop()
    {
        var containers = Directory.EnumerateFiles(Web, "*.razor", SearchOption.AllDirectories)
            .SelectMany(file => Container().Matches(File.ReadAllText(file)).Select(tag => (File: Path.GetFileName(file), Tag: tag.Value)))
            .ToList();

        Assert.NotEmpty(containers);
        Assert.All(containers, container => Assert.True(
            container.Tag.Contains(" ItemDraggingClass=\"hp-dragging\"", StringComparison.Ordinal), $"{container.File}: {container.Tag}"));
    }

    [Fact]
    public void MudBlazor_still_calls_the_strip_and_the_list_what_the_rule_does()
    {
        // Both names are MudBlazor's own: an update that renames them would bring the dead strip back.
        var names = System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(typeof(MudBlazor.MudDropContainer<>).Assembly.Location));
        var shifted = System.Text.Encoding.Unicode.GetString(File.ReadAllBytes(typeof(MudBlazor.MudDropContainer<>).Assembly.Location).AsSpan(1));

        Assert.All(["mud-drop-container", "mud-drop-zone", "mud-drop-item-preview-start", "mud-dropitem-placeholder"], name =>
            Assert.True(names.Contains(name, StringComparison.Ordinal) || shifted.Contains(name, StringComparison.Ordinal), name));
    }

    [GeneratedRegex("<MudDropContainer\\b[^\\n]*")]
    private static partial Regex Container();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "HomePort.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Run the tests from the repository.");
    }
}
