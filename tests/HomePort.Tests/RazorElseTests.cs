using System.Text.RegularExpressions;

namespace HomePort.Tests;

/// <summary>An "else" that lost its "if" (somebody replaced the block before it) is plain text to Razor: it builds, and people see the code.</summary>
public sealed partial class RazorElseTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public RazorElseTests(HomePortFactory factory) => _factory = factory;

    [Fact]
    public void Every_else_follows_a_block()
    {
        var web = Path.Combine(RepositoryRoot(), "src", "HomePort.Web");
        var files = Directory.EnumerateFiles(web, "*.razor", SearchOption.AllDirectories).ToList();

        Assert.NotEmpty(files);
        Assert.Empty(files.SelectMany(file => Loose(File.ReadAllText(file)).Select(line => $"{Path.GetFileName(file)}: {line}")));
    }

    [Theory]
    [InlineData("@if (a)\n{\n    <p />\n}\nelse\n{\n}", 0)]
    [InlineData("@if (a)\n{\n}\n@* why *@\nelse if (b)\n{\n}", 0)]
    [InlineData("<Result />\n  else if (b)\n{\n}", 1)]
    [InlineData("<Result />\r\nelse\r\n{\r\n}", 1)]
    public void An_else_after_markup_is_found(string razor, int found) => Assert.Equal(found, Loose(razor).Count());

    [Fact]
    public async Task The_SHIP_page_shows_no_code_and_isnt_checking_by_itself()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = await _factory.SignedInClientAsync(await _factory.AddUserAsync("razor-else", OwnWaters.Identity.GroupLevels.Admin));

        var html = await client.GetStringAsync(new Uri("/admin/homepage/ship", UriKind.Relative), ct);

        Assert.Contains("SHIP URL", html, StringComparison.Ordinal);
        Assert.DoesNotContain("_busy", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Checking SHIP", html, StringComparison.Ordinal);
    }

    private static IEnumerable<string> Loose(string razor) => Else().Matches(razor)
        .Where(match => !Comments().Replace(razor[..match.Index], string.Empty).TrimEnd().EndsWith('}'))
        .Select(match => match.Value.Trim());

    [GeneratedRegex(@"^[ \t]*else\b[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex Else();

    [GeneratedRegex(@"@\*.*?\*@|<!--.*?-->|//[^\n]*", RegexOptions.Singleline)]
    private static partial Regex Comments();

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
