namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Whether a synced picture may replace someone's current one when overwriting is off (docs/spec/auth-and-sso.md §8):
/// only if they have none, a Gravatar picture, a group's default image, a picture sync stored earlier, the identity
/// provider's own <c>picture</c> URL, or a local path whose file is gone. Anything else was picked by hand.
/// </summary>
internal static class AvatarRules
{
    public static bool IsReplaceable(string? current, string? providerPicture, IEnumerable<string?> groupImages, Func<string, bool> localFileExists) =>
        IsReplaceableWhateverTheGroups(current, providerPicture, localFileExists) || IsGroupImage(current, groupImages);

    /// <summary>
    /// The rules that don't need the group images: when this is true the picture may be replaced, otherwise only
    /// <see cref="IsGroupImage"/> can still allow it. Lets callers skip reading the groups.
    /// </summary>
    public static bool IsReplaceableWhateverTheGroups(string? current, string? providerPicture, Func<string, bool> localFileExists)
    {
        current = current?.Trim();
        if (string.IsNullOrEmpty(current) || AvatarFiles.IsSynced(current) || IsGravatar(current))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(providerPicture) && string.Equals(current, providerPicture.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        return !localFileExists(current);
    }

    /// <summary>Whether <paramref name="current"/> is one of the groups' default images.</summary>
    public static bool IsGroupImage(string? current, IEnumerable<string?> groupImages)
    {
        current = current?.Trim();
        return !string.IsNullOrEmpty(current) &&
               groupImages.Any(image => !string.IsNullOrWhiteSpace(image) && string.Equals(current, image.Trim(), StringComparison.Ordinal));
    }

    public static bool IsGravatar(string reference)
    {
        reference = reference.Trim();
        // A browser completes //host with the page's own scheme.
        if (!Uri.TryCreate(reference.StartsWith("//", StringComparison.Ordinal) ? "https:" + reference : reference, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        var host = uri.Host.TrimEnd('.');
        return host.Equals("gravatar.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".gravatar.com", StringComparison.OrdinalIgnoreCase);
    }
}
