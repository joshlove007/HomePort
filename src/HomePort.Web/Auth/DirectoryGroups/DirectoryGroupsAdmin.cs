using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Components.Admin.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.DirectoryGroups;

/// <summary>Saving the directory group mapping (<c>/admin/signin/directory-groups</c>): checks, the Admin confirmation and the audit entry.</summary>
internal static class DirectoryGroupsAdmin
{
    /// <summary>At most this many mappings, so a sign-in never compares an unbounded list.</summary>
    public const int MaxMappings = 200;

    public static readonly AdminError OnlyAdmins = new(StatusCodes.Status403Forbidden, "Only admins can change the directory group mapping.");

    public static readonly AdminError ConfirmAdmin = new(StatusCodes.Status409Conflict,
        "This directory group mapping makes people Admins or Co-Admins at their next sign-in, so saving it needs a confirmation.");

    /// <summary>
    /// Saves <paramref name="submitted"/> as the <c>groups</c> of the <c>ldap</c> section for an Admin. A save that changes
    /// who the mapping makes Admins or Co-Admins (<see cref="NeedsConfirmation"/>) is refused unless
    /// <paramref name="adminConfirmed"/>, which the page sets after asking, and the Admin confirms it's them
    /// (<see cref="FreshCode"/>, with <paramref name="code"/>).
    /// </summary>
    public static async Task<AdminError?> SaveAsync(
        IServiceProvider services, CurrentUser caller, TimeProvider time, DirectoryGroupSettings submitted, bool adminConfirmed, string? code,
        CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.IsScopedToken)
        {
            return OnlyAdmins;
        }

        var db = services.GetRequiredService<HomePortDb>();
        if (await ProblemAsync(db, submitted, cancellationToken) is { } problem)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
        }

        var store = services.GetRequiredService<SettingsStore>();
        var ldap = await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var before = ldap.Groups;
        if (NeedsConfirmation(before, submitted))
        {
            if (!adminConfirmed)
            {
                return ConfirmAdmin;
            }

            if (await new Confirmation(code).RequireAsync(AdminCall.ForPage(services, caller), ConfirmGroup.SignIn, "directory-groups-code", cancellationToken) is { } refused)
            {
                return refused;
            }
        }

        ldap.Groups = new DirectoryGroupSettings
        {
            Enabled = submitted.Enabled,
            Mappings = submitted.Mappings.ToDictionary(m => m.Key.Trim(), m => m.Value),
            NestedGroups = submitted.NestedGroups,
            DefaultGroupId = submitted.DefaultGroupId,
            DenyWhenNoMatch = submitted.DenyWhenNoMatch,
        };
        await store.SaveAsync(LdapSettings.Section, ldap, cancellationToken);
        AdminAudit.Add(db, caller, time, "ldap.groups", Describe(ldap.Groups));
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>What's wrong with <paramref name="settings"/>, or null: blank, long or repeated keys, unknown groups, too many mappings.</summary>
    internal static async Task<string?> ProblemAsync(HomePortDb db, DirectoryGroupSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Mappings.Count > MaxMappings)
        {
            return $"Use at most {MaxMappings} mappings.";
        }

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in settings.Mappings.Keys.Select(k => k.Trim()))
        {
            if (key.Length == 0 || key.Length > GroupMappingRows.SourceLimit)
            {
                return $"Each directory group needs a name or DN of at most {GroupMappingRows.SourceLimit} characters.";
            }

            // Keys only differing in case would be one mapping at sign-in (names and DNs compare without case).
            if (!keys.Add(key))
            {
                return $"\"{key}\" is mapped twice.";
            }
        }

        var groupIds = (await db.Groups.AsNoTracking().Select(g => g.Id).ToListAsync(cancellationToken)).ToHashSet();
        if (settings.Mappings.Values.Any(g => !groupIds.Contains(g)) || (settings.DefaultGroupId is { } id && !groupIds.Contains(id)))
        {
            return "Pick HomePort groups that exist.";
        }

        return null;
    }

    /// <summary>
    /// Whether saving <paramref name="after"/> over <paramref name="before"/> needs a confirmation: <paramref name="after"/>
    /// makes people Admins or Co-Admins, and anything that decides who differs from what's saved (switching it on, a
    /// mapping to Co-Admin or Admin added, removed, changed or moved, the nested groups switch, "everyone else", and, while
    /// "everyone else" gets Co-Admin or Admin, every mapping, since each one keeps people out of it).
    /// </summary>
    internal static bool NeedsConfirmation(DirectoryGroupSettings before, DirectoryGroupSettings after) =>
        PrivilegeFingerprint(after) is { } fingerprint && fingerprint != PrivilegeFingerprint(before);

    // Everything that decides who the mapping makes a Co-Admin or Admin, or null when it makes nobody one.
    private static string? PrivilegeFingerprint(DirectoryGroupSettings settings)
    {
        var privilegedDefault = PrivilegedDefault(settings);
        if (!settings.Enabled || (!privilegedDefault && !settings.Mappings.Values.Any(Privileged)))
        {
            return null;
        }

        var mappings = settings.Mappings.Where(m => privilegedDefault || Privileged(m.Value)).Select(m => new KeyValuePair<string, int>(m.Key.Trim(), m.Value));
        return JsonSerializer.Serialize(new { settings.NestedGroups, settings.DenyWhenNoMatch, settings.DefaultGroupId, Mappings = mappings.ToList() });
    }

    private static bool Privileged(int groupId) => groupId <= GroupLevels.CoAdmin;

    private static bool PrivilegedDefault(DirectoryGroupSettings settings) =>
        settings.DefaultGroupId is { } id && Privileged(id) && !settings.DenyWhenNoMatch;

    /// <summary>
    /// Who <paramref name="settings"/> makes Admins and Co-Admins, in words, for the confirmation: every mapped group and
    /// "everyone else" when that gets Co-Admin or Admin, for example <c>everyone in "HP Admins" becomes an Admin and every
    /// directory account no mapping matches becomes a Co-Admin</c>.
    /// </summary>
    internal static string PrivilegedPopulations(DirectoryGroupSettings settings)
    {
        var nested = settings.NestedGroups ? " (also through nested groups)" : string.Empty;
        var parts = new List<string>();
        foreach (var (groupId, role) in new[] { (GroupLevels.Admin, "an Admin"), (GroupLevels.CoAdmin, "a Co-Admin") })
        {
            var keys = settings.Mappings.Where(m => m.Value == groupId).Select(m => $"\"{m.Key.Trim()}\"").ToList();
            if (keys.Count > 0)
            {
                parts.Add($"everyone in {Join(keys, "or")}{nested} becomes {role}");
            }
        }

        if (PrivilegedDefault(settings))
        {
            parts.Add($"every directory account no mapping matches becomes {(settings.DefaultGroupId == GroupLevels.Admin ? "an Admin" : "a Co-Admin")}");
        }

        return parts.Count == 0 ? "nobody becomes an Admin or Co-Admin" : Join(parts, "and");
    }

    private static string Join(List<string> items, string last) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} {last} {items[^1]}";
    // Counts and switches only: group names come from the directory and DNs can be long.
    private static string Describe(DirectoryGroupSettings settings)
    {
        var admins = settings.Mappings.Count(m => m.Value == GroupLevels.Admin);
        var mappings = settings.Mappings.Count == 1 ? "1 mapping" : $"{settings.Mappings.Count} mappings";
        var noMatch = settings.DenyWhenNoMatch ? "sign-in refused" : settings.DefaultGroupId is null ? "keep their group" : "the group for everyone else";
        return $"Directory group mapping {(settings.Enabled ? "on" : "off")}: {mappings} ({admins} to Admin), nested groups {(settings.NestedGroups ? "on" : "off")}, no match: {noMatch}";
    }
}
