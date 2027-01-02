using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Admin;

/// <summary>Records admin changes in the audit log. Details name what changed, never a value that could be a secret.</summary>
internal static class AdminAudit
{
    /// <summary>
    /// Adds the entry to <paramref name="db"/>; it's written with the caller's next SaveChanges. <paramref name="via"/> is
    /// <see cref="AdminVia.Stamp"/> when shared code runs for an API call outside a write transaction.
    /// </summary>
    public static void Add(HomePortDb db, CurrentUser caller, TimeProvider time, string action, string detail, string? via = null) =>
        Write(db, caller, time.GetUtcNow().UtcDateTime, action, detail, via);

    /// <summary>The same for something that happened <paramref name="at"/> an earlier time.</summary>
    public static void Add(HomePortDb db, CurrentUser caller, DateTime at, string action, string detail) => Write(db, caller, at, action, detail, via: null);

    /// <summary>
    /// Adds the entry for a change made through <paramref name="call"/>: who (the token's owner for a token, the approving
    /// Admin for a plan) and through what (<see cref="AdminVia.Stamp"/>, so the log says which token, plan or channel made
    /// it). A plan's changes also name the token that asked for them, at the end of the detail.
    /// </summary>
    public static void Add(AdminCall call, string action, string detail)
    {
        if (call.Trust is { Recorded: false } trust && IsOwnItemChange(action))
        {
            trust.Recorded = true;
            Write(call, ApiTokens.ApiTokenTrust.AppliedAction, $"Token '{call.Via.TokenName}' changed Rigging's items without approval: {action}, {detail}");
        }

        if (call.Via is { Kind: AdminVia.Plan, TokenName: { } token })
        {
            detail = $"{detail}; asked for by token '{token}'";
        }

        Write(call, action, detail);
    }

    private static bool IsOwnItemChange(string action) =>
        action.StartsWith("tab.", StringComparison.Ordinal) || action.StartsWith("category.", StringComparison.Ordinal) ||
        action.StartsWith("gate.app.", StringComparison.Ordinal);

    private static void Write(AdminCall call, string action, string detail) =>
        Write(call.Db, call.Caller, call.Now, action, detail, call.Via.Stamp);

    private static void Write(HomePortDb db, CurrentUser caller, DateTime time, string action, string detail, string? via)
    {
        RepairWatch.NoteCaller(db, caller, time, via);
        db.AuditLog.Add(new AuditEntry
        {
            Time = time,
            UserId = caller.Id,
            Username = caller.Username,
            Action = action,
            Detail = detail.Length > 2000 ? detail[..2000] : detail,
            Via = via,
        });
    }

    /// <summary>The newest audit entry's id, before a change whose entries come from code that doesn't know the call.</summary>
    public static async Task<long> LastIdAsync(HomePortDb db, CancellationToken cancellationToken) =>
        await db.AuditLog.MaxAsync(a => (long?)a.Id, cancellationToken) ?? 0;

    /// <summary>
    /// Gives the entries written since <paramref name="lastBefore"/> without a Via (by shared code that audits with a
    /// database and a caller only) this call's Via. Inside <see cref="AdminWrite.RunAsync"/> the transaction holds
    /// SQLite's write lock, so every one of them is this call's.
    /// </summary>
    public static Task StampViaAsync(AdminCall call, long lastBefore, CancellationToken cancellationToken) =>
        call.Db.AuditLog.Where(a => a.Id > lastBefore && a.Via == null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Via, call.Via.Stamp), cancellationToken);

    /// <summary>
    /// "; in group 4", after a new account's description: the group it starts in, so the Overview can tell a new Admin
    /// from an ordinary account (<c>ActivityText.StandsAlone</c>).
    /// </summary>
    public static string InGroup(int groupId) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"; in group {groupId}");

    /// <summary>
    /// "group 4 to 0", in a <c>user.update</c> entry's list of changes. The security alerts follow accounts into and out
    /// of the Admin and Co-Admin groups by it (<c>AuditAlerts</c>), so every path that moves an account writes it.
    /// </summary>
    public static string GroupChange(int from, int to) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"group {from} to {to}");

    /// <summary>
    /// The <c>user.update</c> entry for a group a sign-in gave an account by a mapping (single sign-on, a directory):
    /// "User 5 'bob': group 4 to 0, from keycloak group mapping". Nobody made the change by hand, so it names no one;
    /// <paramref name="source"/> says which mapping (no quotes in it). <paramref name="alsoChanged"/> names anything else the
    /// same change did, between the two ("group 4 to 0, local password copy removed, from directory group mapping"); the
    /// group change stays first, where the security alerts read it. Add it with the change, so both are saved together.
    /// </summary>
    public static AuditEntry MappedGroup(User user, int from, int to, string source, DateTime time, IEnumerable<string>? alsoChanged = null) => new()
    {
        Time = time,
        Action = "user.update",
        Detail = Describe("User", user.Id, user.Username, [GroupChange(from, to), .. alsoChanged ?? [], $"from {source}"]),
    };

    /// <summary>
    /// The <c>user.create</c> entry for an account a sign-in created: "User 5 'bob' created at sign-in with keycloak; in
    /// group 4", in the account's own name. The group at the end is what the security alerts and the Overview read.
    /// </summary>
    public static AuditEntry CreatedAtSignIn(User user, string source, DateTime time) => new()
    {
        Time = time,
        UserId = user.Id,
        Username = user.Username,
        Action = "user.create",
        Detail = $"{Describe("User", user.Id, user.Username)} created at sign-in {source}{InGroup(user.GroupId)}",
    };

    /// <summary>For example <c>Tab 5 'Plex': name, url</c>.</summary>
    public static string Describe(string kind, int id, string name, IEnumerable<string>? changed = null)
    {
        var fields = changed?.ToList();
        return fields is { Count: > 0 } ? $"{kind} {id} '{name}': {string.Join(", ", fields)}" : $"{kind} {id} '{name}'";
    }
}
