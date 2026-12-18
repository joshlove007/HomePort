namespace HomePort.Web.Auth;

/// <summary>
/// The directory photo read as the person themselves during their directory sign-in, kept in the request's items for
/// the profile picture hook that runs after it. Active Directory usually refuses lookups by an anonymous bind, so this
/// is the only read that works without a lookup account. Never logged; it lives only as long as the request.
/// </summary>
internal sealed class DirectoryPhoto
{
    private static readonly object Key = new();

    private DirectoryPhoto(byte[]? photo) => Photo = photo;

    /// <summary>Null when the person has no photo.</summary>
    public byte[]? Photo { get; }

    /// <summary>Keeps the photo of a lookup that asked for it (even when the person has none).</summary>
    public static void Remember(HttpContext http, LdapPerson person)
    {
        if (person.PhotoRead)
        {
            http.Items[Key] = new DirectoryPhoto(person.Photo);
        }
    }

    /// <summary>What this request's sign-in read, or null when it read nothing (no lookup, or a later request such as a two-factor step).</summary>
    public static DirectoryPhoto? Take(HttpContext http)
    {
        if (!http.Items.TryGetValue(Key, out var value))
        {
            return null;
        }

        http.Items.Remove(Key);
        return value as DirectoryPhoto;
    }

    /// <summary>Puts back a photo kept elsewhere meanwhile (with a two-factor challenge) for this request's hooks.</summary>
    public static void Keep(HttpContext http, DirectoryPhoto? photo)
    {
        if (photo is not null)
        {
            http.Items[Key] = photo;
        }
    }
}
