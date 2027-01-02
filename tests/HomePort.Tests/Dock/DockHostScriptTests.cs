using System.Diagnostics;

namespace HomePort.Tests.Dock;

/// <summary>
/// The host scripts' own rules (origins, sources, envelope, text, paths, rates, grants, each capability; status reads),
/// run in Node by <c>dock-host.test.mjs</c> and <c>dock-status.test.mjs</c>. Skipped where Node isn't installed (it is on
/// CI); <c>HOMEPORT_NODE</c> can name it.
/// </summary>
public sealed class DockHostScriptTests
{
    [Fact]
    public Task The_host_script_passes_its_tests() => RunAsync("dock-host.test.mjs", "DOCK_HOST_JS", "dock-host.js");

    [Fact]
    public Task The_status_script_passes_its_tests() => RunAsync("dock-status.test.mjs", "DOCK_STATUS_JS", "dock-status.js");

    /// <summary>What closes the window with SHIP's card.</summary>
    [Fact]
    public Task The_ship_card_window_passes_its_tests() => RunAsync("ship-card.test.mjs", "SHIP_CARD_JS", "ship-card.js");

    [Fact]
    public Task Browser_badge_reads_pass_their_tests() => RunAsync("dock-ui.test.mjs", "DOCK_UI_JS", "dock-ui.js");

    [Fact]
    public Task Docked_sections_fill_the_header_before_More() => RunAsync("dock-sections.test.mjs", "DOCK_UI_JS", "dock-ui.js");

    /// <summary>The page that waits while HomePort restarts (RestartHomePort.razor).</summary>
    [Fact]
    public Task Waiting_for_a_restart_passes_its_tests() => RunAsync("restart.test.mjs", "RESTART_JS", "restart.js", "Backups");

    /// <summary>What counts as a person using HomePort (ShipActivityEndpoints).</summary>
    [Fact]
    public Task Only_what_a_person_does_is_passed_on() => RunAsync("activity.test.mjs", "ACTIVITY_JS", "activity.js");

    /// <summary>The times on the account pages, in a time zone where the day differs from UTC's.</summary>
    [Fact]
    public Task Times_on_the_account_pages_are_the_readers_own() => RunAsync("account.test.mjs", "ACCOUNT_JS", "account.js");

    /// <summary>The search (QuickSwitcher.razor) and a window that's open on top of the page.</summary>
    [Fact]
    public Task The_search_passes_its_tests() => RunAsync("palette.test.mjs", "PALETTE_JS", "palette.js");

    private static async Task RunAsync(string tests, string variable, string script, string folder = "Dock")
    {
        var node = Node();
        Assert.SkipWhen(node is null, "Node isn't installed here.");
        var start = new ProcessStartInfo(node!)
        {
            ArgumentList = { "--test", Path.Combine(AppContext.BaseDirectory, folder, tests) },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Environment = { [variable] = Script(script) },
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var errors = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.True(process.ExitCode == 0, await output + await errors);
    }


    internal static string? Node()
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

    private static string Script(string name)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var path = Path.Combine(folder.FullName, "src", "HomePort.Web", "wwwroot", "js", name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException(name);
    }
}
