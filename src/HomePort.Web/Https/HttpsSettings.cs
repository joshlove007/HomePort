using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Address;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Https;

[JsonConverter(typeof(JsonStringEnumConverter<HttpsState>))]
internal enum HttpsState
{
    /// <summary>HomePort only answers on its http port, as it always did.</summary>
    Off,

    /// <summary>It answers on https too. Nothing sends anyone there and nothing else changes.</summary>
    Testing,

    /// <summary>It's the way in: plain http sends people to it, and once that's confirmed browsers are told to insist on it.</summary>
    On,
}

/// <summary>
/// HomePort's own https (settings section <c>https</c>; docs/https.md). Off until an Admin turns it on, so an install behind
/// a reverse proxy never notices. Only <see cref="HttpsAdmin"/> writes it, and <see cref="EdgeListeners"/> brings the open
/// ports in line with it.
/// </summary>
internal sealed class HttpsSettings
{
    public const string Section = "https";
    public const int DefaultPort = 8443;
    public const int DefaultRedirectPort = 8081;

    public HttpsState State { get; set; }

    /// <summary>The port HomePort listens on for https. A published container port or a router can give it another number outside.</summary>
    public int Port { get; set; } = DefaultPort;

    /// <summary>The port for plain http that will only send people to https.</summary>
    public int RedirectPort { get; set; } = DefaultRedirectPort;

    /// <summary>
    /// This server's own address that https answers on, and no other; null for all of them. HomePort's http port is closed on
    /// it then (<see cref="EdgeListeners.IsClosed"/>), so nobody there gets round https.
    /// </summary>
    public string? Address { get; set; }

    /// <summary>The server's address on the home network when <see cref="Address"/> is null: a container can't find that out itself.</summary>
    public string? LocalAddress { get; set; }

    /// <summary>
    /// Addresses of tunnels and proxies at home that say nothing about their visitors, who are unknown then
    /// (<see cref="UnknownPeer.Tunnel"/>). Null until an Admin answered whether there are any; empty for none.
    /// </summary>
    public List<string>? Tunnels { get; set; }

    /// <summary>When the <c>admin</c> command turned it off: so what's saved differs from a change that was waiting, which can't undo it then.</summary>
    public DateTime? ResetAt { get; set; }

    /// <summary>Fields a later version adds.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    [JsonIgnore]
    public IPAddress? Bound => IPAddress.TryParse(Address, out var address) ? address : null;

    /// <summary>Whether <paramref name="address"/> is one of <see cref="Tunnels"/>.</summary>
    /// <param name="address">Plain (<see cref="HostNetworks.Plain"/>).</param>
    public bool IsTunnel(IPAddress address) => Tunnels?.Contains(address.ToString()) == true;

    /// <summary>The address people at home can open without a name (<see cref="EdgeRequests.IsLocal"/>).</summary>
    [JsonIgnore]
    public IPAddress? Local => Bound is { } bound && !IPAddress.IsLoopback(bound) ? bound : IPAddress.TryParse(LocalAddress, out var address) ? address : null;

    /// <summary><c>https://192.168.1.10:8443</c>, or null when HomePort doesn't know the address.</summary>
    [JsonIgnore]
    public string? LocalUrl => Local is { } address ? new UriBuilder(Uri.UriSchemeHttps, address.ToString(), Port).Uri.GetLeftPart(UriPartial.Authority) : null;

    /// <summary>Stands for what's saved, for a page that mustn't undo a change it never showed.</summary>
    public string Version() => $"{State}/{Port}/{RedirectPort}/{Address}/{LocalAddress}/{(Tunnels is null ? "?" : string.Join(',', Tunnels))}";

    /// <summary>
    /// Whether https is on in the database, or was before a change that may still be undone. Read inside the write that
    /// depends on it.
    /// </summary>
    public static async Task<bool> IsOnAsync(HomePortDb db, AddressChanges changes, CancellationToken cancellationToken)
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Name == Section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        var waiting = (await changes.ReadAsync(db, cancellationToken)).Settings.Pending?.Sections.Find(section => section.Section == Section);
        return Parse(json)?.State == HttpsState.On || Parse(waiting?.Json)?.State == HttpsState.On;
    }

    /// <summary>The saved section, or null when it can't be read. Nothing is open then.</summary>
    public static HttpsSettings? Parse(string? json)
    {
        try
        {
            return json is null ? new HttpsSettings() : (HttpsSettings?)SettingsStore.Deserialize(json, typeof(HttpsSettings));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
