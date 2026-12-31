using Yarp.ReverseProxy.Configuration;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Whether YARP took the last configuration <see cref="GateConfig"/> gave it. It takes all of it or nothing, and only says so
/// in its own log and here. After a refusal no app is served (their routes are new ones YARP doesn't know) until one loads.
/// </summary>
internal sealed class GateLoad : IConfigChangeListener
{
    private volatile bool _failed;

    public bool Failed => _failed;

    public void ConfigurationLoadingFailed(IProxyConfigProvider configProvider, Exception exception) => _failed = true;

    public void ConfigurationLoaded(IReadOnlyList<IProxyConfig> proxyConfigs)
    {
        // Only read so far; Applied or ApplyingFailed follows.
    }

    public void ConfigurationApplyingFailed(IReadOnlyList<IProxyConfig> proxyConfigs, Exception exception) => _failed = true;

    public void ConfigurationApplied(IReadOnlyList<IProxyConfig> proxyConfigs) => _failed = false;
}
