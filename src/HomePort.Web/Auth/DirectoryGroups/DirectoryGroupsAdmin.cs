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
        "Mapping directory groups to Admin needs a confirmation: everyone in them gets full control of HomePort at their next sign-in.");

    /// <summary>
    /// Saves <paramref name="submitted"/> as the <c>groups</c> of the <c>ldap</c> section for an Admin. A mapping that
    /// would newly make people Admins (a mapping or the "everyone else" group to Admin, or switching such a mapping on)
    /// is refused unless <paramref name="adminConfirmed"/>, which the page sets after asking.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(
        IServiceProvider services, CurrentUser caller, TimeProvider time, DirectoryGroupSettings submitted, bool adminConfirmed, CancellationToken cancellationToken)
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
        if (!adminConfirmed && NewAdminTargets(before, submitted).Count > 0)
        {
            return ConfirmAdmin;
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
    /// The ways <paramref name="after"/> makes people Admins that <paramref name="before"/> didn't: keys mapped to Admin
    /// (compared trimmed and without case) and <c>*</c> for "everyone else", while the mapping is on.
    /// </summary>
    internal static List<string> NewAdminTargets(DirectoryGroupSettings before, DirectoryGroupSettings after)
    {
        var had = AdminTargets(before);
        return [.. AdminTargets(after).Where(target => !had.Contains(target))];
    }

    private static HashSet<string> AdminTargets(DirectoryGroupSettings settings)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!settings.Enabled)
        {
            return targets;
        }

        targets.UnionWith(settings.Mappings.Where(m => m.Value == GroupLevels.Admin).Select(m => m.Key.Trim()));
        if (settings.DefaultGroupId == GroupLevels.Admin && !settings.DenyWhenNoMatch)
        {
            targets.Add("*");
        }

        return targets;
    }

    // Counts and switches only: group names come from the directory and DNs can be long.
    private static string Describe(DirectoryGroupSettings settings)
    {
        var admins = settings.Mappings.Count(m => m.Value == GroupLevels.Admin);
        var mappings = settings.Mappings.Count == 1 ? "1 mapping" : $"{settings.Mappings.Count} mappings";
        var noMatch = settings.DenyWhenNoMatch ? "sign-in refused" : settings.DefaultGroupId is null ? "keep their group" : "the group for everyone else";
        return $"Directory group mapping {(settings.Enabled ? "on" : "off")}: {mappings} ({admins} to Admin), nested groups {(settings.NestedGroups ? "on" : "off")}, no match: {noMatch}";
    }
}
