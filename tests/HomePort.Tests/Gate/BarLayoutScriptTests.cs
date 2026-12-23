using System.Diagnostics;

namespace HomePort.Tests.Gate;

public sealed class BarLayoutScriptTests
{
    [Fact]
    public async Task The_top_bar_moves_a_clipped_drawer_and_loads_strict_csp_profile_data()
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
        var script = Path.Combine(AppContext.BaseDirectory, "Gate", "bar-layout.test.mjs");
        var start = new ProcessStartInfo(node!)
        {
            ArgumentList = { "--test", script },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["HOMEPORT_BAR_JS"] = Source() },
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, await output + await errors);
    }

    private static string Source()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "src", "HomePort.Web", "Gate", "Proxy", "bar.js");
            if (File.Exists(path))
            {
                return path;
            }
        }
        throw new FileNotFoundException("bar.js");
    }
}
