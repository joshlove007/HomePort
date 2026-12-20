using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.DirectoryGroups;

/// <summary>One directory group in a preview, and the mapping (with its HomePort group) that matched it, if any.</summary>
internal sealed record DirectoryGroupPreviewGroup(string Name, string Dn, string? MappedBy, int? MappedTo);

/// <summary>
/// What "Test as user" shows. <see cref="Status"/>: <c>ok</c>, <c>setup</c> (no directory to ask), <c>error</c> (the
/// lookup account's search failed), <c>not-found</c> or <c>unreadable</c> (found, but not all their groups could be read).
/// <see cref="GroupId"/> is the HomePort group they'd get, null when theirs stays (or sign-in is refused, <see cref="Denied"/>).
/// </summary>
internal sealed record DirectoryGroupPreviewResult(
    string Status,
    string Message,
    IReadOnlyList<DirectoryGroupPreviewGroup> Groups,
    int GroupCount,
    bool Truncated,
    int? GroupId,
    string? GroupName,
    bool Denied,
    string? Account);

/// <summary>
/// "Test as user" on the directory groups page (and its endpoint): looks one person up with the lookup account, lists
/// their directory groups (at most <see cref="ShownGroups"/>) and says which HomePort group the mapping gives and why.
/// No password is involved and nothing is changed; every lookup is audited and counts towards the same small rate limit
/// as the user attributes preview. Admins only.
/// </summary>
internal static class DirectoryGroupPreview
{
    public const int ShownGroups = 50;

    public static readonly AdminError OnlyAdmins = new(StatusCodes.Status403Forbidden, "Only admins can test the directory group mapping.");

    /// <summary>
    /// Runs the preview for <paramref name="caller"/> with <paramref name="draft"/> (the form as it is, saved or not) or,
    /// when null, the saved mapping. Returns an error instead for a caller who isn't an Admin, a bad name or too many lookups.
    /// </summary>
    public static async Task<(DirectoryGroupPreviewResult? Result, AdminError? Error)> RunAsync(
        IServiceProvider services, CurrentUser caller, string? username, DirectoryGroupSettings? draft, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.IsScopedToken)
        {
            return (null, OnlyAdmins);
        }

        var name = (username ?? string.Empty).Trim();
        if (name.Length is 0 or > PasswordSignIn.MaxNameLength || name.Any(char.IsControl))
        {
            return (null, new AdminError(StatusCodes.Status400BadRequest, "Type a short user name."));
        }

        if (!services.GetRequiredService<IdentityPreviews>().TryLookup(caller.Id ?? 0))
        {
            return (null, new AdminError(StatusCodes.Status429TooManyRequests, $"That's {IdentityPreviews.MaxLookups} lookups in a few minutes; try again shortly."));
        }

        // Recorded before the directory is asked.
        var db = services.GetRequiredService<HomePortDb>();
        var time = services.GetRequiredService<TimeProvider>();
        AdminAudit.Add(db, caller, time, "ldap.groups-preview", $"looked up '{(name.Length > 100 ? name[..100] : name)}'");
        await db.SaveChangesAsync(cancellationToken);

        var ldap = await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        if (!ldap.Enabled || !ldap.IsConfigured || string.IsNullOrWhiteSpace(ldap.BaseDn))
        {
            return (Empty("setup", "Turn the directory on and set its servers and base DN on the Sign-in page first."), null);
        }

        var settings = draft ?? ldap.Groups;
        var query = new LdapGroupQuery(settings.NestedGroups && ldap.DirectoryType is not ("openLdap" or "freeIpa"));
        var lookup = await services.GetRequiredService<LdapDirectory>().LookUpAsync(ldap, name, includePhoto: false, cancellationToken, query);
        if (lookup.Status != LdapBindStatus.Ok)
        {
            return (Empty("error", $"The lookup account couldn't search the directory ({lookup.Status}). Check it on the Sign-in page. At sign-in, people keep their group while the directory can't be read."), null);
        }

        if (lookup.Person is not { } person)
        {
            return (Empty("not-found", "No single entry matched that name (none, more than one, or the lookup account may not read it)."), null);
        }

        if (person.Groups is not { } groups)
        {
            return (Empty("unreadable", "Found them, but not all their groups could be read (no base DN, the lookup account may not search or read every group, or the directory pointed elsewhere for part of the answer). At sign-in they'd keep their group."), null);
        }

        var homeGroups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(cancellationToken);
        var decision = DirectoryGroupMapper.Decide(settings, groups);
        // Each group with the mapping that counts for it the way Decide picks: the most privileged, the earlier on a tie.
        var listed = groups.Items
            .Select(group => (Group: group, Name: DirectoryGroupMapper.NameOf(group)))
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Take(ShownGroups)
            .Select(g => settings.Mappings.Where(m => DirectoryGroupMapper.Matches(m.Key, g.Group)).Select(m => (KeyValuePair<string, int>?)m).MinBy(m => m!.Value.Value) is { } mapping
                ? new DirectoryGroupPreviewGroup(g.Name, g.Group.Dn, mapping.Key.Trim(), mapping.Value)
                : new DirectoryGroupPreviewGroup(g.Name, g.Group.Dn, null, null))
            .ToList();

        var target = await DirectoryGroupSync.TargetAsync(db, settings, decision, cancellationToken);
        var newAccountGroup = target ?? homeGroups.FirstOrDefault(g => g.IsDefault)?.Id ?? GroupLevels.User;
        var account = await FindAccountAsync(db, ldap, name, cancellationToken);
        var why = Why(decision, target, newAccountGroup, homeGroups);

        // The exemptions sign-in makes, before anything is said: a local account is never changed or refused, and the
        // last active Admin is never demoted or refused.
        var gives = target;
        var denied = decision.Outcome == DirectoryGroupOutcome.Deny ||
                     (account.User is null && decision.Outcome == DirectoryGroupOutcome.Unreadable && settings.DenyWhenNoMatch);
        if (account.User is not null && !account.Managed)
        {
            (gives, denied) = (null, false);
            why = "The mapping never changes the group of a local HomePort account or refuses its sign-in.";
        }
        else if (account.LastActiveAdmin && (denied || (gives is { } to && to != GroupLevels.Admin)))
        {
            why = denied
                ? "No mapping matches, and sign-in needs one to, but they're the last active Admin: they may still sign in and stay Admin."
                : $"Admin: they're the last active Admin, so they stay Admin. Otherwise the mapping would say: {why}";
            (gives, denied) = (GroupLevels.Admin, false);
        }

        var result = new DirectoryGroupPreviewResult(
            "ok", settings.Enabled ? why : $"The mapping is off, so sign-in changes nothing. Switched on: {why}",
            listed, groups.Items.Count, groups.Truncated,
            gives, gives is { } id ? GroupLabels.Name(id, homeGroups) : null,
            denied, AccountText(account, gives, denied, newAccountGroup, homeGroups));
        return (result, null);
    }
    private static DirectoryGroupPreviewResult Empty(string status, string message) => new(status, message, [], 0, false, null, null, false, null);

    private static string Why(DirectoryGroupDecision decision, int? target, int newAccountGroup, IReadOnlyList<Group> groups)
    {
        string Name(int id) => GroupLabels.Name(id, groups);
        switch (decision.Outcome)
        {
            case DirectoryGroupOutcome.Mapped when decision.Winner is { } winner:
                var given = target is { } id ? Name(id) : null;
                var from = $"\"{winner.Key.Trim()}\" matches their group {DirectoryGroupMapper.NameOf(winner.Group)}";
                var others = decision.Matches.Count > 1 ? $", the most privileged of {decision.Matches.Count} matching mappings" : string.Empty;
                return given is null ? $"{from}{others}, but its HomePort group no longer exists, so their group stays as it is."
                    : target == winner.GroupId ? $"{given}: {from}{others}."
                    : $"{given}: {from}{others}, but its HomePort group no longer exists, so they get the default group.";
            case DirectoryGroupOutcome.Default:
                return target is { } fallback
                    ? $"{Name(fallback)}: no mapping matches, so they get the group for everyone else."
                    : "No mapping matches, and the group for everyone else no longer exists, so their group stays as it is.";
            case DirectoryGroupOutcome.Deny:
                return "Sign-in refused: no mapping matches, and sign-in needs one to.";
            case DirectoryGroupOutcome.Unreadable:
                return $"They're in more than {LdapGroupQuery.DefaultLimit} groups, so HomePort can't be sure it read them all: their group stays as it is.";
            default:
                return $"No mapping matches: an existing account keeps its group, a new one gets {Name(newAccountGroup)}.";
        }
    }

    /// <summary>The HomePort account a directory name reaches, whether the mapping manages it, and whether it's the last active Admin.</summary>
    private sealed record PreviewAccount(User? User, bool Managed, bool LastActiveAdmin);

    // The account linked to this name in this directory, else the one with this user name (which the mapping leaves alone
    // unless it's a directory account of that name).
    private static async Task<PreviewAccount> FindAccountAsync(HomePortDb db, LdapSettings ldap, string name, CancellationToken cancellationToken)
    {
        var subject = PasswordSignIn.DirectorySubject(PasswordSignIn.NormalizeUsername(name));
        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var linked = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer && l.Subject == subject)
            .Select(l => l.User)
            .FirstOrDefaultAsync(cancellationToken);
        var user = linked ?? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username == subject, cancellationToken);
        if (user is null)
        {
            return new PreviewAccount(null, false, false);
        }

        var managed = DirectoryGroupSync.Manages(user, subject);
        return new PreviewAccount(user, managed, managed && await DirectoryGroupSync.IsLastActiveAdminAsync(db, user, cancellationToken));
    }

    // What sign-in would do to that account, after the exemptions.
    private static string AccountText(PreviewAccount account, int? gives, bool denied, int newAccountGroup, IReadOnlyList<Group> groups)
    {
        if (account.User is not { } user)
        {
            return denied
                ? "No HomePort account yet, and their first sign-in would be refused."
                : $"No HomePort account yet: their first sign-in creates one in {GroupLabels.Name(newAccountGroup, groups)}.";
        }

        var current = GroupLabels.Name(user.GroupId, groups);
        if (!account.Managed)
        {
            return $"{user.Username} is a local HomePort account ({current}): it keeps its group and its sign-in.";
        }

        if (denied)
        {
            return $"Their directory account is in {current}; its sign-in would be refused, its local password copy removed and its sessions ended.";
        }

        return gives is not { } to || to == user.GroupId
            ? $"Their directory account is in {current} and stays there{(account.LastActiveAdmin ? " (the last active Admin)" : string.Empty)}."
            : $"Their directory account is in {current}; their next sign-in moves it to {GroupLabels.Name(to, groups)}.";
    }
}