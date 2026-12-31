using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HomePort.Web.Tabs;

namespace HomePort.Web.Compat;

/// <summary>
/// "Is this host answering, and how fast?" for <c>POST /api/v2/ping</c>: a TCP connection to the host's port (80
/// unless the entry names one: <c>host</c>, <c>host:port</c> or an http(s) URL, as a tab's <c>ping_url</c>), timed in
/// whole milliseconds and closed at once; nothing is sent. Only addresses the frame check may contact
/// (<see cref="FrameCheck.IsAllowedAddress"/>): LAN addresses yes, loopback, link-local, multicast and cloud metadata
/// addresses never, checked on the address actually dialled. Tests swap <see cref="AllowAddress"/> by registering
/// their own instance.
/// </summary>
internal sealed class HostPing
{
    public static HostPing Default { get; } = new();

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public Func<IPAddress, bool> AllowAddress { get; init; } = FrameCheck.IsAllowedAddress;

    /// <summary>
    /// The connection time in ms; <c>false</c> when nothing answered in time or the connection was refused; null when
    /// <paramref name="entry"/> isn't a host HomePort contacts (malformed, or only disallowed addresses).
    /// </summary>
    public async Task<object?> PingAsync(string entry, CancellationToken cancellationToken)
    {
        if (Parse(entry) is not var (host, port))
        {
            return null;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Timeout);
        IPAddress[] usable;
        try
        {
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, budget.Token);
            usable = addresses.Where(AllowAddress).ToArray();
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (usable.Length == 0)
        {
            return null;
        }

        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        var started = Stopwatch.GetTimestamp();
        try
        {
            await socket.ConnectAsync(usable, port, budget.Token);
            return (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The host and port of <c>host</c>, <c>host:port</c>, <c>[v6]:port</c> or an http(s) URL; null for anything else.</summary>
    internal static (string Host, int Port)? Parse(string? entry)
    {
        entry = entry?.Trim();
        if (string.IsNullOrEmpty(entry) || entry.Length > 300)
        {
            return null;
        }

        if (entry.Contains("://", StringComparison.Ordinal))
        {
            return FrameCheck.IsCheckableUrl(entry, out var url) ? (url.HostName().Trim('[', ']'), url.Port) : null;
        }

        // A bare IPv6 address has several colons and no brackets; anything with one colon or brackets may carry a port.
        if (!entry.Contains('[', StringComparison.Ordinal) && entry.Count(c => c == ':') > 1)
        {
            return IPAddress.TryParse(entry, out var bare) ? (bare.ToString(), 80) : null;
        }

        if (!Uri.TryCreate("http://" + entry, UriKind.Absolute, out var parsed) || parsed.PathAndQuery != "/" || parsed.UserInfo.Length > 0 ||
            parsed.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic || entry.EndsWith('/'))
        {
            return null;
        }

        return (parsed.HostName().Trim('[', ']'), parsed.Port);
    }
}
