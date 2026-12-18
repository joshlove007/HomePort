using System.Net;

namespace HomePort.Web.Hosting;

/// <summary>
/// Forwarded headers from an address outside <see cref="HomePortOptions.TrustedProxyNetworks"/> are ignored (on
/// purpose), which behind a misconfigured proxy shows up as wrong client IPs or http links. Say so once in the log.
/// </summary>
internal static partial class UntrustedProxyWarning
{
    public static IApplicationBuilder UseUntrustedProxyWarning(this IApplicationBuilder app, IReadOnlyList<IPNetwork> trustedNetworks)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UntrustedProxyWarning).FullName!);
        var warned = 0;
        return app.Use((context, next) =>
        {
            if (Volatile.Read(ref warned) == 0 &&
                HasForwardedHeaders(context.Request.Headers) &&
                context.Connection.RemoteIpAddress is { } remote &&
                !IsTrusted(remote, trustedNetworks) &&
                Interlocked.Exchange(ref warned, 1) == 0)
            {
                LogUntrusted(logger, remote.ToString());
            }

            return next(context);
        });
    }

    internal static bool IsTrusted(IPAddress address, IReadOnlyList<IPNetwork> trustedNetworks)
    {
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return trustedNetworks.Any(network => network.Contains(plain) || network.Contains(address));
    }

    private static bool HasForwardedHeaders(IHeaderDictionary headers) =>
        headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("X-Forwarded-Proto") || headers.ContainsKey("X-Forwarded-Host");

    [LoggerMessage(EventId = 200, Level = LogLevel.Warning, Message =
        "Ignored X-Forwarded-* headers from {Address}, which isn't a trusted proxy. If HomePort runs behind a reverse proxy " +
        "at that address, add its network to HomePort:TrustedProxyNetworks (for example HomePort__TrustedProxyNetworks__0=172.16.0.0/12). " +
        "This is only logged once.")]
    private static partial void LogUntrusted(ILogger logger, string address);
}
