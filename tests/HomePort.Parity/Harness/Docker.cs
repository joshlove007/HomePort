using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;

namespace HomePort.Parity;

/// <summary>
/// Runs the docker CLI. Every container the harness starts carries <see cref="Label"/> and the id of the test process,
/// and is removed when the run ends: by its owner's dispose, by a process-exit hook, or by the next run if this process
/// was killed.
/// </summary>
public static class Docker
{
    public const string Label = "homeport.parity";
    public const string ProcessLabel = "homeport.parity.pid";

    private static readonly ConcurrentDictionary<string, byte> Running = new();

    static Docker() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        foreach (var name in Running.Keys)
        {
            RemoveNow(name);
        }
    };

    /// <summary>Runs <c>docker &lt;args&gt;</c> and returns its trimmed output. A non-zero exit throws with docker's error text.</summary>
    public static async Task<string> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken, string? input = null)
    {
        using var process = Start(args, input is not null);
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {args[0]} failed with exit code {process.ExitCode}: {(await error).Trim()}");
        }

        return (await output).Trim();
    }

    /// <summary>Starts a labelled container in the background and remembers it for cleanup.</summary>
    public static async Task RunContainerAsync(string name, IReadOnlyList<string> options, string image, CancellationToken cancellationToken)
    {
        Running[name] = 0;
        await RunAsync(
            ["run", "-d", "--name", name, "--label", Label, "--label", $"{ProcessLabel}={Environment.ProcessId}", .. options, image],
            cancellationToken);
    }

    /// <summary>Force-removes a container and its anonymous volumes. Never throws.</summary>
    public static async Task RemoveContainerAsync(string name)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await RunAsync(["rm", "-f", "-v", name], timeout.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        {
            // Already gone, or docker is unavailable; the next run's orphan sweep catches leftovers.
        }

        Running.TryRemove(name, out _);
    }

    /// <summary>Removes parity containers left behind by test processes that no longer exist (killed runs).</summary>
    public static async Task RemoveOrphansAsync(CancellationToken cancellationToken)
    {
        var listing = await RunAsync(
            ["ps", "-a", "--filter", $"label={Label}", "--format", $"{{{{.Names}}}} {{{{.Label \"{ProcessLabel}\"}}}}"],
            cancellationToken);
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2);
            if (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && !IsAlive(pid))
            {
                await RemoveContainerAsync(parts[0]);
            }
        }
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void RemoveNow(string name)
    {
        try
        {
            using var process = Start(["rm", "-f", "-v", name], redirectInput: false);
            process.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Best effort while the process is exiting.
        }
    }

    private static Process Start(IReadOnlyList<string> args, bool redirectInput)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the docker CLI.");
    }
}
