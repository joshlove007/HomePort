using System.Diagnostics;

namespace HomePort.Tests.Accessibility;

public sealed class AccessibilityScriptTests
{
    [Fact]
    public Task The_switcher_and_admin_skip_pass_their_keyboard_tests() => RunAsync("accessibility.test.mjs");

    [Fact]
    public Task Copy_buttons_copy_with_and_without_the_clipboard_api() => RunAsync("copy.test.mjs");

    [Fact]
    public Task Escape_in_a_dialogs_field_hands_on_what_was_typed_first() => RunAsync("dialog-escape.test.mjs");

    private static async Task RunAsync(string tests)
    {
        var node = Environment.GetEnvironmentVariable("HOMEPORT_NODE") is { Length: > 0 } configured && File.Exists(configured)
            ? configured
            : (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
                .Select(folder => Path.Combine(folder.Trim('"'), OperatingSystem.IsWindows() ? "node.exe" : "node"))
                .FirstOrDefault(File.Exists);
        if (node is null && OperatingSystem.IsWindows())
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
            if (File.Exists(installed))
            {
                node = installed;
            }
        }
        Assert.SkipWhen(node is null, "Node isn't installed here.");
        var start = new ProcessStartInfo(node!)
        {
            ArgumentList = { "--test", Path.Combine(AppContext.BaseDirectory, "Accessibility", tests) },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["HOMEPORT_WEB_JS"] = Scripts() },
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, await output + await errors);
    }

    private static string Scripts()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "src", "HomePort.Web", "wwwroot", "js");
            if (Directory.Exists(path))
            {
                return path;
            }
        }
        throw new DirectoryNotFoundException("HomePort web scripts");
    }
}
