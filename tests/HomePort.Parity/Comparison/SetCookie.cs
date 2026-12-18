using System.Globalization;

namespace HomePort.Parity;

/// <summary>One <c>Set-Cookie</c> header, parsed loosely: Organizr writes <c>expires</c> as <c>Wdy, DD-Mon-YYYY HH:MM:SS GMT</c>.</summary>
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

    public static SetCookie Parse(string header)
    {
        var parts = header.Split(';', StringSplitOptions.TrimEntries);
        var (name, value) = SplitPair(parts[0]);
        string? domain = null, sameSite = null;
        var path = "/";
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
                    path = attribute.Length == 0 ? "/" : attribute;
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

    /// <summary>A cookie being removed: empty value, a non-positive max-age or an expiry in the past.</summary>
    public bool IsDeletion(DateTimeOffset now) => Value.Length == 0 || MaxAge <= 0 || (MaxAge is null && Expires < now);

    /// <summary>How long it lives from <paramref name="now"/>; null for a browser-session cookie.</summary>
    public TimeSpan? Lifetime(DateTimeOffset now) => MaxAge is { } seconds ? TimeSpan.FromSeconds(seconds) : Expires - now;

    private static (string Key, string Value) SplitPair(string text)
    {
        var equals = text.IndexOf('=', StringComparison.Ordinal);
        return equals < 0 ? (text.Trim(), "") : (text[..equals].Trim(), text[(equals + 1)..].Trim());
    }
}
