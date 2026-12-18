using HomePort.Import;

namespace HomePort.Tests;

public sealed class PhpConfigParserTests
{
    [Fact]
    public void Reads_the_array_literal_with_comments_escapes_and_nested_arrays()
    {
        var values = PhpConfigParser.Parse("""
            <?php
            // written by hand
            return array(
                'a' => 'it\'s C:\\path\\n',  # single quotes: only \\ and \' are escapes
                "b" => "tab\there \$5",
                /* numbers */ 'c' => -7, 'd' => 1.5,
                'e' => TRUE, 'f' => null,
                'g' => ['0' => 'x', 1 => 'y',],
            );
            ?>
            """);

        Assert.Equal(@"it's C:\path\n", values["a"]);
        Assert.Equal("tab\there $5", values["b"]);
        Assert.Equal(-7L, values["c"]);
        Assert.Equal(1.5, values["d"]);
        Assert.Equal(true, values["e"]);
        Assert.Null(values["f"]);
        var nested = Assert.IsType<OrderedDictionary<string, object?>>(values["g"]);
        Assert.Equal(["0", "1"], nested.Keys);
    }

    [Theory]
    [InlineData("<?php\nreturn [\n    'a' => getenv('SECRET'),\n];", 3)]
    [InlineData("<?php\nreturn [\n    'a' => 'x' . 'y',\n];", 3)]
    [InlineData("<?php\nreturn [\n\n    'a' => \"hello $name\",\n];", 4)]
    [InlineData("<?php\n$config = [];", 2)]
    [InlineData("<?php\nreturn [\n    'a' => <<<EOT\nx\nEOT,\n];", 3)]
    [InlineData("<?php\nreturn ['a' => 'x'];\nexec('rm -rf /');", 3)]
    public void Rejects_anything_but_literals_naming_the_line(string text, int line)
    {
        var error = Assert.Throws<ImportException>(() => PhpConfigParser.Parse(text));

        Assert.StartsWith($"config.php line {line}:", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Errors_never_echo_unquoted_values()
    {
        var error = Assert.Throws<ImportException>(() => PhpConfigParser.Parse("<?php return ['plexToken' => abcSecret123];"));

        Assert.DoesNotContain("abcSecret123", error.Message, StringComparison.Ordinal);
    }
}
