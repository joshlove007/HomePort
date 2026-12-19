using HomePort.Web.Tabs;

namespace HomePort.Web.Plugins;

/// <summary>
/// How the HealthChecks and ShuckStop plugins reach other servers: the frame check's connection rules (no loopback,
/// link-local, multicast or cloud metadata addresses, checked on the address actually dialled; private LAN addresses
/// are fine), no cookies, no proxy, no redirects followed, certificates checked. Tests register their own handler.
/// </summary>
internal sealed record PluginNetwork(Func<HttpMessageHandler> CreateHandler)
{
    public static PluginNetwork Default { get; } = new(() => FrameCheck.CreateHandler(FrameCheck.IsAllowedAddress, static () => { }));

    /// <summary>An absolute http(s) URL without user name or password.</summary>
    public static bool IsUsableUrl(string? url, out Uri uri) => FrameCheck.IsCheckableUrl(url, out uri);

    /// <summary>The connection refused the address (see <see cref="FrameCheck.IsBlockedAddress"/>).</summary>
    public static bool IsBlockedAddress(Exception exception) => FrameCheck.IsBlockedAddress(exception);
}

/// <summary>The typed client the plugins send their outside requests with (<see cref="PluginNetwork"/>).</summary>
internal sealed class PluginHttp(HttpClient http)
{
    public const int MaxBodyBytes = 1024 * 1024;

    public HttpClient Client => http;
}
