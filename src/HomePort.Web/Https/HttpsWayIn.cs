using System.Globalization;
using System.Net;

namespace HomePort.Web.Https;

/// <summary>
/// Where to open HomePort once a change closes the way the HTTPS page itself was opened, which is also where the change is
/// confirmed: the page can't carry on there, and its Reload can't work.
/// </summary>
/// <param name="Url">The address without a path, or null when HomePort can't know it.</param>
/// <param name="Words">Follows the address, or stands for it: what it is, what it looks like and what it needs.</param>
/// <param name="Closes">The page stops working; false when it goes on, but the change can't be confirmed there.</param>
internal sealed record HttpsWayIn(string? Url, string Words, bool Closes = true)
{
    /// <summary>Null when the change can be confirmed at the page's own address.</summary>
    /// <param name="page">The page's address in the browser.</param>
    /// <param name="door">How the request for the page came in; null when that isn't known.</param>
    /// <param name="portalHost">HomePort's public name: a change is only confirmed there.</param>
    /// <param name="httpPorts">The ports of HomePort's http side.</param>
    public static HttpsWayIn? After(
        HttpsSettings before, HttpsSettings next, Uri page, VisitorDoor? door, string? publicUrl, string? portalHost, IEnumerable<int> httpPorts)
    {
        var chosen = next.Bound is { } bound && !IPAddress.IsLoopback(bound) ? bound : null;
        if (door != VisitorDoor.Https)
        {
            // The http port closes on an address that's chosen for https.
            return chosen is not null && next.Address != before.Address && IPAddress.TryParse(page.Host.Trim('[', ']'), out var here) && HostNetworks.Plain(here).Equals(chosen)
                ? ThroughProxy(page, chosen, publicUrl, httpPorts) : null;
        }

        // Over the https that stops being the way in, confirming shows nothing (EdgeListeners.Problem).
        if (next.State == HttpsState.Off || (before.State == HttpsState.On && next.State != HttpsState.On))
        {
            return ThroughProxy(page, chosen, publicUrl, httpPorts) with { Closes = next.State == HttpsState.Off };
        }

        if (next.Port == before.Port && next.Address == before.Address)
        {
            return null;
        }

        var note = chosen is not null && next.Address != before.Address ? $" That name has to lead to {chosen}." : string.Empty;
        var name = portalHost ?? page.HostName();
        if (next.Port != before.Port && page.Port != before.Port)
        {
            // Docker or a router gives the port another number outside, and only they know the new one.
            return new(null, $"{Origin(name, null)} with the number that Docker or your router gives port {Text(next.Port)} outside, like {Origin(name, next.Port)}.{note}");
        }

        var url = Origin(name, next.Port == before.Port ? page.Port : next.Port);
        return url == page.GetLeftPart(UriPartial.Authority) ? null : new(url, $"over HomePort's own HTTPS.{note}");
    }

    private static HttpsWayIn ThroughProxy(Uri page, IPAddress? chosen, string? publicUrl, IEnumerable<int> httpPorts)
    {
        if (Uri.TryCreate(publicUrl, UriKind.Absolute, out var portal))
        {
            var url = portal.GetLeftPart(UriPartial.Authority);
            return new(url, url == page.GetLeftPart(UriPartial.Authority)
                ? "through your reverse proxy. That name leads straight to HomePort now, so let it lead to the proxy again first."
                : "through your reverse proxy.");
        }

        var port = httpPorts.DefaultIfEmpty(8080).Min();
        var where = chosen is null ? "this server's address" : $"another address of this server than {chosen}";
        return new(null, $"HomePort's http port ({Text(port)}) on {where}, like http://192.168.1.10:{Text(port)}. Docker may give the port another number outside.");
    }

    private static string Origin(string host, int? port) =>
        new UriBuilder(Uri.UriSchemeHttps, host, port ?? 443).Uri.GetLeftPart(UriPartial.Authority);

    private static string Text(int port) => port.ToString(CultureInfo.InvariantCulture);
}
