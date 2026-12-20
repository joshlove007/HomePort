using System.Text.Json.Nodes;

namespace HomePort.Import;

/// <summary>
/// The addresses HomePort's server actually calls for one settings section as the import leaves it (<c>settings</c>):
/// for example JellyStat's internal URL instead of its URL, nothing for JellyStat shown as an iframe, rTorrent's override
/// instead of its URL. HomePort.Web's CredentialBindings answers with the same targets its credential rule compares.
/// The import uses it to flag addresses on the loopback.
/// </summary>
public delegate IReadOnlyList<ServerAddress> ServerAddresses(string section, JsonObject settings);

/// <summary>One address as typed (a list entry on its own) and the settings property it's in.</summary>
public sealed record ServerAddress(string Property, string Address);

/// <summary>
/// The addresses HomePort's server calls that a secret holds (the iCal feeds in <c>homepage.calendar.ical</c>), as
/// <paramref name="value"/> (the imported secret) leaves them: only the entries the client uses. Empty for a secret
/// that holds no address. The import only reads their hosts and never prints anything else of them.
/// </summary>
public delegate IReadOnlyList<string> SecretAddresses(string secretName, string value);
