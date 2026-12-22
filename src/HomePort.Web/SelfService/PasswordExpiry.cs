using System.Globalization;

namespace HomePort.Web.SelfService;

/// <summary>How long until the password expires, for the portal's banner. <see cref="Days"/> is whole days left.</summary>
internal sealed record PasswordExpiryNotice(DateTime Expires, int Days, bool Expired);

/// <summary>
/// The "your password expires soon" heads-up for Active Directory accounts. A directory sign-in reads
/// <see cref="Attribute"/> as the person while it's bound anyway (<see cref="Auth.LdapDirectory.SignInAsync"/>) and the
/// session keeps the answer (<see cref="Data.Session.PasswordExpires"/>): nothing else asks the directory afterwards.
/// Other directories have no such attribute, so they never get the banner.
/// </summary>
internal static class PasswordExpiry
{
    /// <summary>Active Directory's computed expiry time: a FILETIME, 0 or <see cref="long.MaxValue"/> for "never".</summary>
    public const string Attribute = "msDS-UserPasswordExpiryTimeComputed";

    /// <summary>The cookie that hides the banner for the rest of the browser session (no server write).</summary>
    public const string DismissCookie = "homeport_pw_notice";

    /// <summary>The attribute's value as UTC, or null for "never", missing or anything unreadable.</summary>
    public static DateTime? Parse(string? value)
    {
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var fileTime) || fileTime <= 0 || fileTime == long.MaxValue)
        {
            return null;
        }

        try
        {
            return DateTime.FromFileTimeUtc(fileTime);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>The expiry an Active Directory sign-in read, or null (other directories, attribute not read).</summary>
    public static DateTime? FromDirectory(IReadOnlyDictionary<string, string[]>? values) =>
        values is not null && values.TryGetValue(Attribute, out var found) && found is [var first, ..] ? Parse(first) : null;

    /// <summary>The banner to show, or null: no expiry known, more than <paramref name="warningDays"/> away, or the banner is off (0).</summary>
    public static PasswordExpiryNotice? Notice(DateTime? expires, DateTime now, int warningDays)
    {
        if (expires is not { } at || warningDays <= 0)
        {
            return null;
        }

        var left = at - now;
        if (left > TimeSpan.FromDays(warningDays))
        {
            return null;
        }

        return left <= TimeSpan.Zero ? new PasswordExpiryNotice(at, 0, true) : new PasswordExpiryNotice(at, (int)left.TotalDays, false);
    }

    /// <summary>What the banner says, for example "Your password expires in 5 days."</summary>
    public static string Text(PasswordExpiryNotice notice) => notice switch
    {
        { Expired: true } => "Your password has expired.",
        { Days: 0 } => "Your password expires within a day.",
        { Days: 1 } => "Your password expires in 1 day.",
        _ => $"Your password expires in {notice.Days.ToString(CultureInfo.InvariantCulture)} days.",
    };

    /// <summary>
    /// The dismiss cookie's value for one session: a new sign-in shows the banner again. Derived from the session id
    /// one way, so the page never carries the id itself.
    /// </summary>
    public static string DismissValue(string sessionId) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"homeport-password-notice:{sessionId}")))[..16];
}
