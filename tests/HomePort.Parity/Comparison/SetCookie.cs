using System.Globalization;

namespace HomePort.Parity;

/// <summary>
/// One <c>Set-Cookie</c> header, parsed loosely: Organizr writes <c>expires</c> as <c>Wdy, DD-Mon-YYYY HH:MM:SS GMT</c>.
/// <see cref="Path"/> is the path the browser stores, so a cookie without one gets the request's default path.
/// </summary>
public sealed record SetCookie(
    string Name,
    string Value,
    string? Domain,
    string Path,
    DateTimeOffset? Expires,
    int? MaxAge,
    bool HttpOnly,
    bool Secure,
    string? SameSite)
{
    private static readonly string[] DateFormats =
    [
        "ddd, dd-MMM-yyyy HH:mm:ss 'GMT'",
        "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
        "ddd, dd-MMM-yy HH:mm:ss 'GMT'",
        "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
    ];

    /// <param name="requestPath">The path of the request that got this header, for the default cookie path.</param>
    public static SetCookie Parse(string header, string requestPath)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var (name, value) = SplitPair(parts[0]);
        string? domain = null, sameSite = null;
        var path = DefaultPath(requestPath);
        DateTimeOffset? expires = null;
        int? maxAge = null;
        bool httpOnly = false, secure = false;

        foreach (var part in parts.Skip(1).Where(p => p.Length > 0))
        {
            var (key, attribute) = SplitPair(part);
            switch (key.ToUpperInvariant())
            {
                case "DOMAIN":
                    domain = attribute.Length == 0 ? null : attribute.ToLowerInvariant();
                    break;
                case "PATH":
                    // RFC 6265 §5.2.4: an empty value, or one not starting with "/", means the default path.
                    path = attribute.StartsWith('/') ? attribute : DefaultPath(requestPath);
                    break;
                case "EXPIRES":
                    expires = DateTimeOffset.TryParseExact(attribute, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
                    break;
                case "MAX-AGE":
                    maxAge = int.TryParse(attribute, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
                    break;
                case "HTTPONLY":
                    httpOnly = true;
                    break;
                case "SECURE":
                    secure = true;
                    break;
                case "SAMESITE":
                    sameSite = attribute.ToLowerInvariant();
                    break;
                default:
                    break;
            }
        }

        return new SetCookie(name, value, domain, path, expires, maxAge, httpOnly, secure, sameSite);
    }

    /// <summary>A cookie being removed: a non-positive max-age or an expiry in the past. An empty value alone doesn't
    /// delete anything; browsers keep and send it.</summary>
    public bool IsDeletion(DateTimeOffset now) => MaxAge <= 0 || (MaxAge is null && Expires < now);

    /// <summary>How long it lives from <paramref name="now"/>; null for a browser-session cookie.</summary>
    public TimeSpan? Lifetime(DateTimeOffset now) => MaxAge is { } seconds ? TimeSpan.FromSeconds(seconds) : Expires - now;

    /// <summary>RFC 6265 §5.1.4: the request path up to (not including) its last "/", or "/" (<c>/api/v2/login</c> -> <c>/api/v2</c>).</summary>
    public static string DefaultPath(string requestPath)
    {
        var path = requestPath.Split('?')[0];
        var lastSlash = path.LastIndexOf('/');
        return !path.StartsWith('/') || lastSlash <= 0 ? "/" : path[..lastSlash];
    }

    private static (string Key, string Value) SplitPair(string text)
    {
        var equals = text.IndexOf('=', StringComparison.Ordinal);
        return equals < 0 ? (text.Trim(), "") : (text[..equals].Trim(), text[(equals + 1)..].Trim());
    }
}
