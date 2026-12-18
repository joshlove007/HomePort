namespace HomePort.Web.Sso;

/// <summary>Reads the app addresses admins enter.</summary>
internal static class SsoUrls
{
    /// <summary>
    /// An absolute http(s) URL, or null. A bare host like <c>jellyfin:8096</c> gets <c>http://</c> (Organizr accepted
    /// those too); anything else, including other schemes and user info in the address, is refused.
    /// </summary>
    public static Uri? Parse(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return null;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               uri.Host.Length > 0 &&
               uri.UserInfo.Length == 0 &&
               uri.Query.Length == 0 &&
               uri.Fragment.Length == 0
            ? uri
            : null;
    }

    /// <summary>True for an https address whose host is an IP address: its certificate must name that address to pass the check.</summary>
    public static bool IsHttpsIpAddress(string? value) =>
        Parse(value) is { } uri && uri.Scheme == Uri.UriSchemeHttps && uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;

    /// <summary>Why <paramref name="value"/> can't be saved as an app address, or null when it can (empty is fine).</summary>
    public static string? Problem(string label, string? value) =>
        string.IsNullOrWhiteSpace(value) || Parse(value) is not null
            ? null
            : $"{label} must be an http:// or https:// address without a query, for example https://jellyfin.example.com.";
}
