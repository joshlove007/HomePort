using System.Diagnostics;

namespace HomePort.Tests.Dock;

/// <summary>
/// The host script's own rules (origins, sources, envelope, text, paths, rates, grants, each capability), run in Node
/// by <c>dock-host.test.mjs</c>. Skipped where Node isn't installed (it is on CI); <c>HOMEPORT_NODE</c> can name it.
/// </summary>
public sealed class DockHostScriptTests
{
    [Fact]
    public async Task The_host_script_passes_its_tests()
    {
        var node = Node();
        Assert.SkipWhen(node is null, "Node isn't installed here.");
        var start = new ProcessStartInfo(node!)
        {
            ArgumentList = { "--test", Path.Combine(AppContext.BaseDirectory, "Dock", "dock-host.test.mjs") },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { ["DOCK_HOST_JS"] = Script() },
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.True(process.ExitCode == 0, await output + await errors);
    }


    private static string? Node()
    {
        if (Environment.GetEnvironmentVariable("HOMEPORT_NODE") is { Length: > 0 } configured && File.Exists(configured))
        {
            return configured;
        }

        var name = OperatingSystem.IsWindows() ? "node.exe" : "node";
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Select(folder => Path.Combine(folder.Trim('"'), name))
            .FirstOrDefault(File.Exists);
    }

    private static string Script()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "src", "HomePort.Web", "wwwroot", "js", "dock-host.js");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("dock-host.js");
    }
}
