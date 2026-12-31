using System.Text.RegularExpressions;

namespace HomePort.Web.Hosting;

/// <summary>
/// The commands HomePort tells people to run on its server, worded for how it runs here. In a container it can't know
/// the container's name, but the host name is normally its id, which every docker command takes as well. A host name
/// somebody chose may be anything, so then the command has <see cref="AnyContainer"/> to fill in.
/// </summary>
internal sealed partial class HostCommands(bool inContainer, string hostName, string program)
{
    /// <summary>Stands for the container's name where HomePort doesn't know what it's called.</summary>
    public const string AnyContainer = "<container>";

    private const string Assembly = "HomePort.Web.dll";

    private readonly string _container = ContainerId().IsMatch(hostName) ? hostName : AnyContainer;

    /// <summary>This process: the image sets <c>DOTNET_RUNNING_IN_CONTAINER</c>.</summary>
    public static HostCommands Current { get; } = new(
        Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true", Environment.MachineName, Path.Combine(AppContext.BaseDirectory, Assembly));

    public bool InContainer => inContainer;

    /// <summary>Whether the commands need the container's name filled in.</summary>
    public bool NeedsName => inContainer && _container == AnyContainer;

    /// <summary>The same commands without this server's container id or folders, for a page anybody may open.</summary>
    public HostCommands ForStrangers => new(inContainer, string.Empty, Assembly);

    /// <summary><c>admin</c> with <paramref name="arguments"/> (docs/admin-cli.md).</summary>
    /// <param name="asks">The command asks for something, so it needs a terminal.</param>
    public string Admin(string arguments, bool asks = false) => inContainer
        ? $"docker exec {(asks ? "-it " : string.Empty)}{_container} dotnet {Assembly} admin {arguments}"
        : $"dotnet {(program.Contains(' ', StringComparison.Ordinal) ? $"\"{program}\"" : program)} admin {arguments}";

    /// <summary>Makes the first Admin on the server.</summary>
    public string CreateAdmin => Admin("create-admin <user>", asks: true);

    /// <summary>Shows HomePort's log; null when it isn't in a container, where only whoever started it knows.</summary>
    public string? Log => inContainer ? $"docker logs {_container}" : null;

    /// <summary>Restarts HomePort; null when it isn't in a container.</summary>
    public string? Restart => inContainer ? $"docker restart {_container}" : null;

    [GeneratedRegex(@"\A[0-9a-f]{12}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerId();
}
