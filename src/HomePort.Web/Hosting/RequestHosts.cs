using System.Globalization;

namespace HomePort.Web.Hosting;

/// <summary>
/// The host a request asked for, in ASCII (<see cref="HostNames.Ascii"/>). <c>Request.Host</c> has international names in
/// their readable form, which equals no name HomePort keeps, so compare and write these instead.
/// </summary>
internal static class RequestHosts
{
    /// <summary>The name without the port, otherwise as it was sent.</summary>
    public static string HostName(this HttpRequest request) => request.Host.HostName();

    /// <inheritdoc cref="HostName(HttpRequest)"/>
    public static string HostName(this HostString host) => HostNames.Ascii(host.Host);

    /// <summary>The name with the port, if it was sent.</summary>
    public static string Authority(this HttpRequest request) =>
        request.Host is { HasValue: true, Value: { } value } host && !value.All(char.IsAscii)
            ? host.Port is { } port ? string.Create(CultureInfo.InvariantCulture, $"{host.HostName()}:{port}") : host.HostName()
            : request.Host.Value ?? string.Empty;
}
