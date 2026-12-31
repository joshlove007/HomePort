using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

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

    /// <summary>
    /// The reminder for the signed-in session of <paramref name="http"/>, or null: no expiry known for this sign-in, not
    /// due yet, or closed for this session (the dismiss cookie). Read for the portal's announcement bar.
    /// </summary>
    public static async Task<PasswordReminder?> ReminderAsync(HttpContext http, DateTime now)
    {
        if (CurrentUser.From(http).SessionId is not { } sessionId)
        {
            return null;
        }

        var dismissValue = DismissValue(sessionId);
        if (http.Request.Cookies[DismissCookie] == dismissValue)
        {
            return null;
        }

        var services = http.RequestServices;
        // Only an Active Directory sign-in, or a single sign-on that says when (SHIP), has one; everyone else stops here.
        var expires = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => s.PasswordExpires)
            .FirstOrDefaultAsync(http.RequestAborted);
        if (expires is null)
        {
            return null;
        }

        var store = services.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<SelfServiceSettings>(SelfServiceSettings.Section, http.RequestAborted);
        return Notice(expires, now, settings.PasswordExpiryNoticeDays) is { } notice
            ? new PasswordReminder(notice, await Dock.DockApps.OutsideAsync(store, settings.PasswordPortal.ChangeLink, http.RequestAborted), settings.PasswordPortal.DisplayName, dismissValue)
            : null;
    }
}

/// <summary>
/// The password reminder as the announcement bar shows it: the <see cref="Notice"/>, where to change the password (null
/// without a password portal), the portal's name, and the value the dismiss cookie gets when it's closed.
/// </summary>
internal sealed record PasswordReminder(PasswordExpiryNotice Notice, string? ChangeLink, string PortalName, string DismissValue)
{
    /// <summary>Its place among the announcements: an expired password is Critical, one about to expire a Warning.</summary>
    public AnnouncementSeverity Severity => Notice.Expired ? AnnouncementSeverity.Critical : AnnouncementSeverity.Warning;
}
