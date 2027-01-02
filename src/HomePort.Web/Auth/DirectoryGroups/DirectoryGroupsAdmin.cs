using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Components.Admin.Oidc;
using HomePort.Web.Settings;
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
        CancellationToken cancellationToken) =>
        caller.IsScopedToken ? OnlyAdmins
            : await SaveAsync(AdminCall.ForPage(services, caller), submitted, adminConfirmed, new Confirmation(code), cancellationToken);

    /// <summary>
    /// The save itself, which the admin API shares. A save that only lets more people sign in (<see cref="LetsMoreIn"/>) is
    /// confirmed too, without the question about admin rights.
    /// </summary>
    public static async Task<AdminError?> SaveAsync(
        AdminCall call, DirectoryGroupSettings submitted, bool adminConfirmed, Confirmation? confirmation, CancellationToken cancellationToken)
    {
        if (call.Caller.GroupId != GroupLevels.Admin)
        {
            return OnlyAdmins;
        }

        var (db, services) = (call.Db, call.Services);
        if (await ProblemAsync(db, submitted, cancellationToken) is { } problem)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, problem);
        }

        var store = services.GetRequiredService<SettingsStore>();
        var ldap = await store.GetToRepairAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var before = ldap.Groups;
        var admins = NeedsConfirmation(before, submitted);
        if (admins && !adminConfirmed)
        {
            return ConfirmAdmin;
        }

        // While the directory's settings can't be read nobody signs in there, and this may be all that was missing.
        if ((ldap.Damaged || admins || LetsMoreIn(before, submitted) || (call.IsToken && await TakesRightsAsync(db, before, submitted, cancellationToken))) && await SignInChanges.ConfirmAsync(call, confirmation, "directory-groups-code", cancellationToken) is { } refused)
        {
            return refused;
        }

        ldap.Groups = new DirectoryGroupSettings
        {
            Enabled = submitted.Enabled,
            Mappings = submitted.Mappings.ToDictionary(m => m.Key.Trim(), m => m.Value),
            NestedGroups = submitted.NestedGroups,
            DefaultGroupId = submitted.DefaultGroupId,
            DenyWhenNoMatch = submitted.DenyWhenNoMatch,
            // Saved as it was shown, it's still only empty because it couldn't be read.
            Unreadable = before.Unreadable && submitted is { Enabled: true, DenyWhenNoMatch: true, Mappings.Count: 0 },
        };
        return before.Unreadable || ldap.Damaged
            ? await SignInMethods.KeepAnAdminWayInAsync(services, SecretFiles.UnknownCount, SaveAsync, cancellationToken, named: call.Allows(AdminApi.AgentScopes.Read))
            : await SaveAsync();

        async Task<AdminError?> SaveAsync()
        {
            if (ldap.Damaged)
            {
                await SaveOnlyGroupsAsync(store, ldap.Groups, cancellationToken);
                AdminAudit.Add(db, call.Caller, call.Time, SettingsRepair.Action, $"Set the directory groups again; '{LdapSettings.Section}' couldn't be read{SettingsRepair.Listed(ldap)}");
                RepairWatch.NoteRepair(db, LdapSettings.Section);
            }
            else
            {
                await store.SaveAsync(LdapSettings.Section, ldap, cancellationToken);
            }

            AdminAudit.Add(db, call.Caller, call.Time, "ldap.groups", Describe(ldap.Groups));
            await db.SaveChangesAsync(cancellationToken);
            return await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken) is { UsedForSignIn: true, Groups.Unreadable: true } &&
                !await SignInMethods.AnyAdminCanAsync(services, SecretFiles.UnknownCount, cancellationToken) ? NobodyNamed : null;
        }
    }

    public static readonly AdminError NobodyNamed = new(StatusCodes.Status409Conflict,
        "Not saved: without a mapping the directory would refuse everybody, and no Admin has another way in. Add the groups again, with your Admins' group among them.");

    // The rest of the section stays as it's stored: what can't be read there is still for the Sign-in page to repair, and until then
    // nobody signs in by it.
    private static async Task SaveOnlyGroupsAsync(SettingsStore store, DirectoryGroupSettings groups, CancellationToken cancellationToken)
    {
        JsonObject section = [];
        if (await store.ReadAsync(LdapSettings.Section, cancellationToken) is { } stored)
        {
            try
            {
                using var document = SettingsJson.Open(stored.Json);
                foreach (var (name, value, readable) in document.RootElement.ValueKind == JsonValueKind.Object ? SettingsJson.Fields(document.RootElement).ToList() : [])
                {
                    if (name?.Equals(nameof(LdapSettings.Groups), StringComparison.OrdinalIgnoreCase) == false)
                    {
                        // Half a character can't be written again. Something else that no field reads stands in, so it still has to be repaired.
                        section[name] = readable ? JsonSerializer.SerializeToNode(value) : value.ValueKind == JsonValueKind.Object ? new JsonArray() : new JsonObject();
                    }
                }
            }
            catch (JsonException)
            {
                // Nothing of it can be kept.
            }
        }

        // Without a mode it would read as HomePort's own passwords only, which nobody chose.
        if (!section.Any(field => field.Key.Equals(nameof(LdapSettings.Mode), StringComparison.OrdinalIgnoreCase)))
        {
            section["mode"] = null;
        }

        section["groups"] = JsonSerializer.SerializeToNode(groups, JsonSerializerOptions.Web);
        await store.SaveWholeAsync(LdapSettings.Section, section, cancellationToken);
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

    /// <summary>
    /// Whether <paramref name="after"/> lets people sign in whom <paramref name="before"/> refused because no mapping matches
    /// them: it stops refusing, or a mapping or the nested groups switch may match somebody new.
    /// </summary>
    internal static bool LetsMoreIn(DirectoryGroupSettings before, DirectoryGroupSettings after) =>
        before is { Enabled: true, DenyWhenNoMatch: true } &&
        (after is not { Enabled: true, DenyWhenNoMatch: true } || (after.NestedGroups && !before.NestedGroups) ||
            after.Mappings.Keys.Select(key => key.Trim()).Except(before.Mappings.Keys.Select(key => key.Trim()), StringComparer.OrdinalIgnoreCase).Any());

    /// <summary>
    /// Whether <paramref name="after"/> can take admin rights or the sign-in from somebody <paramref name="before"/> left them:
    /// for a token that's as much as changing an Admin's account. Compared for people in none, one or two of the mapped
    /// groups: whoever one mapping made an Admin may be left with the other. Without a mapping people keep their group, which
    /// only matters when a directory account is an Admin or Co-Admin.
    /// </summary>
    internal static async Task<bool> TakesRightsAsync(HomePortDb db, DirectoryGroupSettings before, DirectoryGroupSettings after, CancellationToken cancellationToken)
    {
        const int Keeps = -1;
        const int Refused = int.MaxValue;
        if (!after.Enabled)
        {
            return false;
        }

        var ids = (await db.Groups.AsNoTracking().Select(g => g.Id).ToListAsync(cancellationToken)).ToHashSet();
        var (old, next) = (Table(before), Table(after));
        // Two groups are enough to show any loss: the one that decided before, and the one that decides now. Somebody in only one is in there as a pair with none.
        var groups = old.Keys.Concat(next.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Select(key => (Was: Of(old, key), Is: Of(next, key))).Append((Was: null, Is: null)).Distinct().ToList();
        // Through other groups a mapping can start or stop to match.
        var (starts, stops) = (after.NestedGroups && !before.NestedGroups, before.NestedGroups && !after.NestedGroups);
        var people = (from one in groups
                      from other in groups
                      select (Was: Gives(before, starts ? one.Was : Least(one.Was, other.Was)), Is: Gives(after, stops ? other.Is : Least(one.Is, other.Is)))).ToList();

        if (people.Exists(p => p.Is == Refused ? p.Was != Refused : p.Was != Keeps && Privileged(p.Was) && p.Is > p.Was))
        {
            return true;
        }

        return people.Exists(p => p.Was == Keeps && p.Is > GroupLevels.Admin) &&
            await db.Users.AnyAsync(u => u.GroupId <= GroupLevels.CoAdmin && u.AuthSource == DirectoryIdentity.Provider && !u.IsLocalAccount, cancellationToken);

        static int? Of(Dictionary<string, int> table, string key) => table.TryGetValue(key, out var id) ? id : null;

        static int? Least(int? one, int? other) => one is null || other < one ? other ?? one : one;

        static ILookup<string, int> Lookup(DirectoryGroupSettings settings) => settings.Mappings.ToLookup(m => NameOf(m.Key), m => m.Value, StringComparer.OrdinalIgnoreCase);

        static Dictionary<string, int> Table(DirectoryGroupSettings settings) => Lookup(settings).ToDictionary(same => same.Key, same => same.Min(), StringComparer.OrdinalIgnoreCase);

        // As DirectoryGroupMapper.Matches compares them.
        static string NameOf(string key) => LdapNames.IsDn(key.Trim()) ? LdapNames.NormalizeDn(key.Trim()) : key[(key.LastIndexOf('\\') + 1)..].Trim();

        // As DirectoryGroupMapper.Decide and DirectoryGroupSync.TargetAsync do.
        int Gives(DirectoryGroupSettings settings, int? mapped)
        {
            if (!settings.Enabled)
            {
                return Keeps;
            }

            return mapped is null && settings.DenyWhenNoMatch ? Refused
                : mapped is { } group && ids.Contains(group) ? group
                : settings.DefaultGroupId is { } fallback && ids.Contains(fallback) ? fallback
                : Keeps;
        }
    }

    /// <summary>
    /// Who can have admin rights through the directory once it's changed from <paramref name="before"/> to
    /// <paramref name="after"/>, in words, or null when nobody can. Any change to it can mean other people or other groups, so
    /// it isn't asked which one this is: a list of the settings that matter would miss the next one.
    /// </summary>
    internal static async Task<string?> GivesAdminRightsAsync(HomePortDb db, LdapSettings before, LdapSettings after, CancellationToken cancellationToken)
    {
        // Off, or without a server, nobody is looked up there. The mapping also counts when the accounts are read again without a sign-in.
        if (!after.Enabled || !after.IsConfigured)
        {
            return null;
        }

        var admins = after.UsedForSignIn && (before.UsedForSignIn ||
            await db.Users.AnyAsync(u => u.GroupId <= GroupLevels.CoAdmin && u.AuthSource == DirectoryIdentity.Provider && !u.IsLocalAccount, cancellationToken));
        var parts = new[]
        {
            admins ? "whoever runs the directory decides whose password counts, for Admins and Co-Admins who sign in with it too" : null,
            PrivilegeFingerprint(after.Groups) is null ? null : PrivilegedPopulations(after.Groups) + " at their next sign-in",
        }.OfType<string>().ToList();
        return parts.Count == 0 ? null : $"With this directory, {string.Join("; ", parts)}.";
    }

    // Everything that decides who the mapping makes a Co-Admin or Admin, or null when it makes nobody one.
    private static string? PrivilegeFingerprint(DirectoryGroupSettings settings)
    {
        var privilegedDefault = PrivilegedDefault(settings);
        if (!settings.Enabled || (!privilegedDefault && !settings.Mappings.Values.Any(Privileged)))
        {
            return null;
        }

        // All of it but the mappings that don't matter, so a new setting counts by itself.
        var deciding = JsonSerializer.SerializeToNode(settings)!.AsObject();
        deciding[nameof(settings.Mappings)] = JsonSerializer.SerializeToNode(
            settings.Mappings.Where(m => privilegedDefault || Privileged(m.Value)).Select(m => new KeyValuePair<string, int>(m.Key.Trim(), m.Value)));
        return deciding.ToJsonString();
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
