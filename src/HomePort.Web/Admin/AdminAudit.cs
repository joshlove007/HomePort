using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Admin;

/// <summary>Records admin changes in the audit log. Details name what changed, never a value that could be a secret.</summary>
internal static class AdminAudit
{
    /// <summary>Adds the entry to <paramref name="db"/>; it's written with the caller's next SaveChanges.</summary>
    public static void Add(HomePortDb db, CurrentUser caller, TimeProvider time, string action, string detail) =>
        db.AuditLog.Add(new AuditEntry
        {
            Time = time.GetUtcNow().UtcDateTime,
            UserId = caller.Id,
            Username = caller.Username,
            Action = action,
            Detail = detail.Length > 2000 ? detail[..2000] : detail,
        });

    /// <summary>
    /// "; in group 4", after a new account's description: the group it starts in, so the Overview can tell a new Admin
    /// from an ordinary account (<c>ActivityText.StandsAlone</c>).
    /// </summary>
    public static string InGroup(int groupId) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"; in group {groupId}");

    /// <summary>For example <c>Tab 5 'Plex': name, url</c>.</summary>
    public static string Describe(string kind, int id, string name, IEnumerable<string>? changed = null)
    {
        var fields = changed?.ToList();
        return fields is { Count: > 0 } ? $"{kind} {id} '{name}': {string.Join(", ", fields)}" : $"{kind} {id} '{name}'";
    }
}
