using System.Net;
using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.AdminApi;

/// <summary>Bootstrap settings for the setup token (<c>HomePort__Setup__...</c>). See docs/admin-api.md#setup-token.</summary>
internal sealed class SetupOptions
{
    public const string SectionName = HomePortOptions.SectionName + ":Setup";

    /// <summary>False turns the setup token off: the first Admin then only comes from <c>admin create-admin</c> or an import.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Print the token in the container log (the easy way to hand it to an agent). False keeps it to the file.</summary>
    public bool TokenInLog { get; set; } = true;

    /// <summary>Also write it to <c>&lt;DataPath&gt;/setup-token</c> (mode 600), deleted once setup is done.</summary>
    public bool TokenFile { get; set; } = true;

    /// <summary>
    /// More networks (CIDR) the setup call is accepted from. By default only loopback and private addresses, so an
    /// install reachable from the internet can't be claimed from outside even by someone who saw the log.
    /// </summary>
    public IList<string> AllowFrom { get; } = [];

    /// <summary>The folder <c>passwordFile</c> in the setup call may name a file in (Docker secrets).</summary>
    public string PasswordFileFolder { get; set; } = "/run/secrets";

    public static string TokenPath(HomePortOptions options) => Path.Combine(options.ResolvedDataPath, "setup-token");

    /// <summary>Loopback, private (10/8, 172.16/12, 192.168/16, fc00::/7, link-local) or in <see cref="AllowFrom"/>.</summary>
    public bool Accepts(IPAddress? address)
    {
        if (address is null)
        {
            return false;
        }

        address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IsLocal(address) || AllowFrom.Any(text => IPNetwork.TryParse(text, out var network) && network.Contains(address));
    }

    internal static bool IsLocal(IPAddress address) =>
        IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal ||
        Private.Any(network => network.Contains(address));

    private static readonly IPNetwork[] Private =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("169.254.0.0/16"),
    ];
}

/// <summary>
/// At startup: when no Admin exists yet, makes the setup token, prints it in the log and writes it to the setup-token
/// file; when one does, makes sure no old file is left.
/// </summary>
internal sealed partial class SetupTokenStartup(
    IServiceScopeFactory scopes, SetupToken token, SetupOptions setup, HomePortOptions options, ILogger<SetupTokenStartup> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!setup.Enabled)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        if (await db.Users.AnyAsync(u => u.GroupId == GroupLevels.Admin, cancellationToken))
        {
            Forget(options);
            return;
        }

        var issued = token.Issue();
        var path = SetupOptions.TokenPath(options);
        var inFile = false;
        if (setup.TokenFile)
        {
            try
            {
                PrivateFile.Write(path, issued + Environment.NewLine, replace: true);
                inFile = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogFileFailed(logger, exception.GetType().Name);
            }
        }

        var until = token.Expires!.Value.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var where = inFile ? $"It's also in {path}. " : string.Empty;
        if (setup.TokenInLog)
        {
            LogToken(logger, until, issued, where);
        }
        else
        {
            LogTokenHidden(logger, until, where);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Deletes the setup-token file, if there is one (setup is done).</summary>
    public static void Forget(HomePortOptions options)
    {
        try
        {
            File.Delete(SetupOptions.TokenPath(options));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The token in it no longer works anyway.
        }
    }

    [LoggerMessage(EventId = 2500, Level = LogLevel.Warning,
        Message = "HomePort has no Admin yet. Setup token (single use, valid until {Until} UTC): {Token} {Where}Use it with POST /api/admin/v1/setup " +
                  "(see docs/admin-api.md), or run: docker exec -it homeport dotnet HomePort.Web.dll admin create-admin <user>")]
    private static partial void LogToken(ILogger logger, string until, string token, string where);

    [LoggerMessage(EventId = 2501, Level = LogLevel.Warning,
        Message = "HomePort has no Admin yet. A setup token (single use, valid until {Until} UTC) was made but not printed (HomePort__Setup__TokenInLog=false). {Where}" +
                  "Or run: docker exec -it homeport dotnet HomePort.Web.dll admin create-admin <user>")]
    private static partial void LogTokenHidden(ILogger logger, string until, string where);

    [LoggerMessage(EventId = 2502, Level = LogLevel.Warning, Message = "Couldn't write the setup-token file ({Error}); the token is only in this log")]
    private static partial void LogFileFailed(ILogger logger, string error);
}
