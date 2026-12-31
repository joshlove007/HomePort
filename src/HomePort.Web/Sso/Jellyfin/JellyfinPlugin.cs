using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Jellyfin;

namespace HomePort.Web.Sso.Jellyfin;

/// <summary>
/// Checks for and installs the owner's "HomePort SSO" Jellyfin plugin (called "Organizr SSO" before 1.1.0.0), which reads the
/// <c>jellyfin_credentials</c> cookie on Jellyfin's own subdomain (docs/spec/api/settings.md, "Jellyfin SSO plugin
/// management"). It is found by its GUID, which the rename kept, so installs under either name count. Used by the compat
/// routes and the Jellyfin admin page. Results carry the status and message the compat routes answer with.
/// </summary>
internal static class JellyfinPlugin
{
    public const string Name = "HomePort SSO";
    public static readonly Guid Id = Guid.Parse("00f007bb-3e0e-4c7b-a3b1-b7f1dd19e0c0", CultureInfo.InvariantCulture);

    public const string NotConfigured = "Set the Jellyfin API URL and API key first";

    /// <summary>
    /// The oldest Jellyfin the plugin has releases for. Keep it in step with the plugin's own minimum: the lowest Jellyfin
    /// line its release workflow builds (<c>.github/workflows/release.yml</c> in joshlove007/jellyfin-plugin-homeport-sso,
    /// which becomes the lowest <c>targetAbi</c> in its manifest).
    /// </summary>
    public static readonly Version MinimumJellyfin = new(10, 11);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PollLimit = TimeSpan.FromSeconds(30);

    // One install at a time: it restarts Jellyfin, and two at once would only race each other.
    private static readonly SemaphoreSlim Installing = new(1, 1);

    internal sealed record Result(int Status, string Message, object? Data = null)
    {
        public bool Succeeded => Status == StatusCodes.Status200OK;
    }

    /// <summary>Whether the plugin is installed, and its version and status if so.</summary>
    public static async Task<Result> StatusAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (await ConnectAsync(services, cancellationToken) is not { } connection)
        {
            return new Result(StatusCodes.Status422UnprocessableEntity, NotConfigured);
        }

        var (client, admin, _) = connection;

        IReadOnlyList<JellyfinPluginInfo> plugins;
        try
        {
            plugins = await client.GetPluginsAsync(admin, cancellationToken);
        }
        catch (IntegrationException exception)
        {
            return new Result(
                StatusCodes.Status500InternalServerError,
                exception.Status is { } status ? $"Jellyfin did not accept the API key ({status})" : "Jellyfin's list of plugins couldn't be read");
        }
        catch (Exception exception) when (IsTransport(exception, cancellationToken))
        {
            return Unreachable(exception);
        }

        var plugin = plugins.FirstOrDefault(p => Guid.TryParse(p.Id, CultureInfo.InvariantCulture, out var id) && id == Id);
        return plugin is null
            ? new Result(StatusCodes.Status200OK, $"{Name} is not installed", new Dictionary<string, object> { ["installed"] = false })
            : new Result(
                StatusCodes.Status200OK,
                // The name Jellyfin shows, so an install that hasn't updated yet still says Organizr SSO.
                $"{(string.IsNullOrWhiteSpace(plugin.Name) ? Name : plugin.Name)} {plugin.Version} is installed ({plugin.Status})",
                new Dictionary<string, object?> { ["installed"] = true, ["version"] = plugin.Version, ["status"] = plugin.Status });
    }

    /// <summary>
    /// Adds the plugin repository if Jellyfin doesn't list it, installs the plugin, waits up to 30 seconds for Jellyfin to
    /// want a restart, then restarts it unless someone is watching something.
    /// </summary>
    public static async Task<Result> InstallAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        if (await ConnectAsync(services, cancellationToken) is not { } connection)
        {
            return new Result(StatusCodes.Status422UnprocessableEntity, NotConfigured);
        }

        var (client, admin, repository) = connection;

        if (!await Installing.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            return new Result(StatusCodes.Status409Conflict, $"{Name} is already being installed. Try again in a minute.");
        }

        var step = "reading the plugin repositories";
        try
        {
            var repositories = await client.GetRepositoriesAsync(admin, cancellationToken);
            if (!repositories.Any(r => string.Equals(r.Url?.Trim(), repository, StringComparison.OrdinalIgnoreCase)))
            {
                step = "adding the plugin repository";
                await client.SetRepositoriesAsync(admin, [.. repositories, new JellyfinRepository(Name, repository, true)], cancellationToken);
            }

            step = "installing the plugin";
            try
            {
                await client.InstallPackageAsync(admin, Name, Id, repository, cancellationToken);
            }
            catch (IntegrationException exception) when (exception.Status == StatusCodes.Status404NotFound)
            {
                // Jellyfin only installs a release built for its own version, and says 404 when the repository has none
                // (or when it couldn't read the repository at all).
                var version = (await client.GetSystemInfoAsync(admin, cancellationToken)).Version;
                return new Result(
                    StatusCodes.Status500InternalServerError,
                    Version.TryParse(version, out var parsed) && parsed < MinimumJellyfin
                        ? $"Jellyfin {parsed} is too old for {Name}: its releases are built for Jellyfin {MinimumJellyfin} and newer. Update Jellyfin first."
                        : $"Jellyfin found no release of {Name} it can install. Check the plugin repository address and that Jellyfin can download it.");
            }

            step = "waiting for the install";
            var time = services.GetRequiredService<TimeProvider>();
            var deadline = time.GetUtcNow() + PollLimit;
            while (!(await client.GetSystemInfoAsync(admin, cancellationToken)).HasPendingRestart)
            {
                if (time.GetUtcNow() >= deadline)
                {
                    return new Result(StatusCodes.Status500InternalServerError, $"{Name} is still installing after 30 seconds. Restart Jellyfin yourself once it's done.");
                }

                await Task.Delay(PollInterval, time, cancellationToken);
            }

            step = "checking who is watching";
            if ((await client.GetSessionsAsync(admin, cancellationToken)).Any(s => s.IsPlaying))
            {
                return new Result(StatusCodes.Status200OK, $"{Name} is installed. Someone is watching, so Jellyfin wasn't restarted; restart it later to finish.");
            }

            step = "restarting Jellyfin";
            await client.RestartAsync(admin, cancellationToken);
            return new Result(StatusCodes.Status200OK, $"{Name} is installed and Jellyfin is restarting.");
        }
        catch (IntegrationException exception)
        {
            return new Result(
                StatusCodes.Status500InternalServerError,
                exception.Status is { } status ? $"Failed {step}: Jellyfin answered {status}" : $"Failed {step}: Jellyfin's answer couldn't be read");
        }
        catch (Exception exception) when (IsTransport(exception, cancellationToken))
        {
            return new Result(StatusCodes.Status500InternalServerError, $"Failed {step}: {Unreachable(exception).Message}");
        }
        finally
        {
            Installing.Release();
        }
    }

    /// <summary>The client, the API-key caller and the repository manifest, or null when the URL or key is missing.</summary>
    private static async Task<(JellyfinClient Client, JellyfinCaller Admin, string Repository)?> ConnectAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var settings = await services.GetRequiredService<SettingsStore>().GetAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, cancellationToken);
        if (settings.ApiUrl is not { } url || await JellyfinSso.ApiKeyAsync(services, settings, cancellationToken) is not { } apiKey)
        {
            return null;
        }

        return (SsoHttp.JellyfinFor(services, settings), new JellyfinCaller(url, JellyfinSso.ServerDeviceId, apiKey), settings.Repository);
    }

    private static bool IsTransport(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private static Result Unreachable(Exception exception) =>
        new(StatusCodes.Status500InternalServerError, exception is HttpRequestException http
            ? $"Could not reach Jellyfin: {http.HttpRequestError}"
            : "Could not reach Jellyfin: no answer in time");
}
