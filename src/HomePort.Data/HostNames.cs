// In the root namespace, so every project's code sees these on Uri without another using.
namespace HomePort;

/// <summary>The host name of an address, for addresses people typed or an app sent.</summary>
public static class HostNames
{
    /// <summary>
    /// <see cref="Uri.IdnHost"/> (international names in ASCII), without its exception: <see cref="Uri"/> accepts some
    /// names that have no ASCII form, such as one with a hyphen before a dot next to an international part, and only
    /// throws when asked for it. Those come back as they were written, so they equal no real host. Before letting anything
    /// through by a suffix of the name, check <see cref="HasValidHost"/>.
    /// </summary>
    public static string HostName(this Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        try
        {
            return uri.IdnHost;
        }
        catch (UriFormatException)
        {
            return uri.Host;
        }
    }

    /// <summary>Whether the address names a host that has an ASCII form, which is what browsers, DNS and headers need.</summary>
    public static bool HasValidHost(this Uri uri) => HostName(uri) is { Length: > 0 } host && host.All(char.IsAscii);
}
