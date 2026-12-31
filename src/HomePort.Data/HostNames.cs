// In the root namespace, so every project's code sees these on Uri without another using.
namespace HomePort;

/// <summary>The host name of an address, for addresses people typed or an app sent.</summary>
public static class HostNames
{
    /// <summary>
    /// <see cref="Uri.IdnHost"/> (international names in ASCII), without its exception: <see cref="Uri"/> accepts some
    /// names that have no ASCII form, such as an international part that starts with <c>xn--</c> itself, and only throws
    /// when asked for it. Those come back as they were written, so they equal no real host. Before letting anything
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

    /// <summary>
    /// A host name from a request in ASCII, as HomePort's names are kept and compared. .NET hands over an international name in
    /// its readable form (<c>Request.Host</c>, the TLS greeting), whatever was sent. An ASCII name comes back exactly as it is.
    /// So does one whose ASCII form reads differently, such as wide letters for <c>example.com</c>: it isn't that name, and
    /// equals none of HomePort's.
    /// </summary>
    public static string Ascii(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.All(char.IsAscii))
        {
            return name ?? string.Empty;
        }

        try
        {
            var mapping = new System.Globalization.IdnMapping();
            var ascii = mapping.GetAscii(name);
            return string.Equals(mapping.GetUnicode(ascii), name, StringComparison.OrdinalIgnoreCase) ? ascii : name;
        }
        catch (ArgumentException)
        {
            return name;
        }
    }

    /// <summary>
    /// The readable form of an ASCII host name (<c>xn--bcher-kva</c> is <c>bücher</c>), or null when it isn't the right way to
    /// write one: then no browser sends it either.
    /// </summary>
    public static string? Readable(string ascii)
    {
        ArgumentNullException.ThrowIfNull(ascii);
        try
        {
            var name = new System.Globalization.IdnMapping().GetUnicode(ascii);
            return string.Equals(Ascii(name), ascii, StringComparison.OrdinalIgnoreCase) && !name.Contains("xn--", StringComparison.OrdinalIgnoreCase) ? name : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Whether the address names a host that has an ASCII form, which is what browsers, DNS and headers need.</summary>
    public static bool HasValidHost(this Uri uri) => HostName(uri) is { Length: > 0 } host && host.All(char.IsAscii);
}
