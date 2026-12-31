using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

public enum OrganizrBaseline
{
    /// <summary>The owner's fork at the commit the spec pins: the reference for MVP behaviour.</summary>
    Fork,

    /// <summary>The official image, for upstream-only behaviour.</summary>
    Upstream,
}

/// <summary>
/// A throwaway Organizr container on a free loopback port (never 8091), installed and seeded with <see cref="FakeInstall"/>.
/// Disposing removes it.
/// </summary>
public sealed class OrganizrContainer : IAsyncDisposable
{
    public const string ForkRepository = "https://github.com/joshlove007/Organizr.git";
    public const string ForkCommit = "2853c1385ac6cc0532756faa0af5b47e34636866";
    public const string ForkImage = "homeport-parity/organizr-fork:2853c13";
    public const string UpstreamImageVariable = "HOMEPORT_PARITY_UPSTREAM_IMAGE";

    /// <summary>The owner's dev container. The harness must never talk to it.</summary>
    public const int ReservedPort = 8091;

    // Where the fork image keeps the fork's tree; it replaces the web root before install.
    private const string ForkSource = "/homeport-parity/fork";

    private static readonly SemaphoreSlim ForkBuild = new(1, 1);

    private OrganizrContainer(string name, OrganizrBaseline baseline)
    {
        Name = name;
        Baseline = baseline;
    }

    public string Name { get; }

    public OrganizrBaseline Baseline { get; }

    public Uri BaseAddress { get; private set; } = new("http://127.0.0.1/");

    public HttpClient Client { get; private set; } = new();

    public static string UpstreamImage =>
        Environment.GetEnvironmentVariable(UpstreamImageVariable) is { Length: > 0 } image ? image : "organizr/organizr:latest";

    public static async Task<OrganizrContainer> StartAsync(OrganizrBaseline baseline, FakeInstall install, string workDirectory, CancellationToken cancellationToken)
    {
        var image = baseline == OrganizrBaseline.Fork ? await EnsureForkImageAsync(cancellationToken) : UpstreamImage;
        var container = new OrganizrContainer($"homeport-parity-{baseline.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}"[..32], baseline);
        try
        {
            // Docker picks the host port; publishing on loopback keeps the container off the LAN.
            await Docker.RunContainerAsync(container.Name, ["-p", "127.0.0.1::80"], image, cancellationToken);
            var port = ParsePort(await Docker.RunAsync(["port", container.Name, "80/tcp"], cancellationToken));
            if (port == ReservedPort)
            {
                throw new InvalidOperationException($"Docker assigned port {ReservedPort}, which is reserved for the owner's dev container.");
            }

            container.BaseAddress = new Uri($"http://127.0.0.1:{port}/");
            container.Client = CreateClient(container.BaseAddress);
            await container.WaitForActionAsync("wizard", cancellationToken);
            if (baseline == OrganizrBaseline.Fork)
            {
                await container.UseForkCodeAsync(cancellationToken);
            }

            await container.InstallAsync(install, Path.Combine(workDirectory, container.Name), cancellationToken);
            await container.WaitForActionAsync("launch", cancellationToken);
            await OrganizrSeed.SeedAsync(container.Client, install, cancellationToken);
            return container;
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Docker.RemoveContainerAsync(Name);
    }

    /// <summary>A client that keeps no cookies and follows no redirects, so every Set-Cookie and Location is visible.</summary>
    public static HttpClient CreateClient(Uri baseAddress) =>
        new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(30),
        };

    internal static int ParsePort(string dockerPortOutput)
    {
        // "127.0.0.1:55001", one line per published address.
        var first = dockerPortOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        return int.Parse(first[(first.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The fork has no Dockerfile of its own: it runs on the official image with its own code. The image bakes the
    /// fork's tree from the Git URL at the pinned commit (BuildKit's <c>ADD &lt;git url&gt;</c>), nobody reads it.
    /// Built once and cached; <c>docker rmi homeport-parity/organizr-fork:2853c13</c> forces a rebuild.
    /// </summary>
    private static async Task<string> EnsureForkImageAsync(CancellationToken cancellationToken)
    {
        await ForkBuild.WaitAsync(cancellationToken);
        try
        {
            try
            {
                await Docker.RunAsync(["image", "inspect", "--format", "{{.Id}}", ForkImage], cancellationToken);
                return ForkImage;
            }
            catch (InvalidOperationException)
            {
                // Not built yet.
            }

            var dockerfile = $"""
                # syntax=docker/dockerfile:1
                FROM {UpstreamImage}
                ADD --keep-git-dir=true {ForkRepository}#{ForkCommit} {ForkSource}
                """;
            await Docker.RunAsync(["build", "--label", Docker.Label, "-t", ForkImage, "-"], cancellationToken, dockerfile);
            return ForkImage;
        }
        finally
        {
            ForkBuild.Release();
        }
    }

    /// <summary>The image's start-up puts upstream code in the web root; swap in the fork's tree before installing.</summary>
    private async Task UseForkCodeAsync(CancellationToken cancellationToken)
    {
        var script = $$"""
            set -e
            cd {{OrganizrInstallFiles.WebRoot}}
            owner="$(stat -c %u:%g .)"
            find . -mindepth 1 -maxdepth 1 -exec rm -rf {} +
            cp -a {{ForkSource}}/. .
            chown -R "$owner" .
            git rev-parse HEAD
            """;
        var head = await Docker.RunAsync(["exec", Name, "sh", "-c", script.ReplaceLineEndings("\n")], cancellationToken);
        if (!head.EndsWith(ForkCommit, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"The fork container runs {head}, expected {ForkCommit}.");
        }
    }

    private async Task InstallAsync(FakeInstall install, string directory, CancellationToken cancellationToken)
    {
        // Same configVersion as the code, so Organizr has no migration to run on first use.
        var launch = await Client.GetFromJsonAsync<JsonNode>("api/v2/launch", cancellationToken);
        var version = launch?["response"]?["data"]?["version"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"{Name}: /api/v2/launch reported no version.");

        Directory.CreateDirectory(directory);
        var config = Path.Combine(directory, "config.php");
        var database = Path.Combine(directory, OrganizrInstallFiles.DatabaseName);
        await File.WriteAllTextAsync(config, OrganizrInstallFiles.ConfigPhp(install, version), cancellationToken);
        OrganizrInstallFiles.CreateDatabase(database);

        await Docker.RunAsync(["exec", Name, "mkdir", "-p", OrganizrInstallFiles.ConfigFolder, OrganizrInstallFiles.DatabaseFolder], cancellationToken);
        await Docker.RunAsync(["cp", database, $"{Name}:{OrganizrInstallFiles.DatabaseFolder}{OrganizrInstallFiles.DatabaseName}"], cancellationToken);
        await Docker.RunAsync(["cp", config, $"{Name}:{OrganizrInstallFiles.ConfigPath}"], cancellationToken);
        await Docker.RunAsync(
            ["exec", Name, "sh", "-c", $"chown -R \"$(stat -c %u:%g {OrganizrInstallFiles.WebRoot})\" {OrganizrInstallFiles.WebRoot}/data {OrganizrInstallFiles.DatabaseFolder}"],
            cancellationToken);
    }

    private async Task WaitForActionAsync(string action, CancellationToken cancellationToken)
    {
        // The first start clones Organizr's code, which can take a while on a slow connection.
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var status = await Client.GetFromJsonAsync<JsonNode>("api/v2/status", cancellationToken);
                last = status?["response"]?["data"]?["action"]?.GetValue<string>();
                if (last == action)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // Still starting.
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }

        throw new TimeoutException($"{Name}: /api/v2/status never reported action '{action}' (last: '{last ?? "no answer"}').");
    }
}
