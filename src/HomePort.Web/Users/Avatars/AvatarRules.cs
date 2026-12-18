namespace HomePort.Web.Users.Avatars;

/// <summary>
/// Whether a synced picture may replace someone's current one when overwriting is off (docs/spec/auth-and-sso.md §8):
/// only if they have none, a Gravatar picture, a group's default image, a picture sync stored earlier, the identity
/// provider's own <c>picture</c> URL, or a local path whose file is gone. Anything else was picked by hand.
/// </summary>
internal static class AvatarRules
{
    public static bool IsReplaceable(string? current, string? providerPicture, IEnumerable<string?> groupImages, Func<string, bool> localFileExists)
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

        if (groupImages.Any(image => !string.IsNullOrWhiteSpace(image) && string.Equals(current, image.Trim(), StringComparison.Ordinal)))
        {
            return true;
        }

        return !localFileExists(current);
    }

    public static bool IsGravatar(string reference) =>
        Uri.TryCreate(reference, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        (uri.Host.Equals("gravatar.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".gravatar.com", StringComparison.OrdinalIgnoreCase));
}
