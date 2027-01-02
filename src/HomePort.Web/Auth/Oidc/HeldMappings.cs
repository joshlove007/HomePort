using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Ship;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>A mapping that waits for an Admin: what it would give, and to whom. Also one that was given a lower level since.</summary>
/// <param name="At">The provider's address and client this is about (<see cref="OidcAdminRights.TargetText"/>).</param>
/// <param name="Mappings">All the provider's mappings: which one counts for a group depends on the others.</param>
/// <param name="Role">The name of the HomePort group it stands for.</param>
/// <param name="Updates">People who have an account get the level too, at their next sign-in. Otherwise only new accounts do.</param>
/// <param name="Elsewhere">It was held for another address than the provider has now, so there's no list and a question decides (<see cref="HeldMappings.LetGoAsync"/>).</param>
/// <param name="People">Everyone in the group now, by SHIP's ids; null when HomePort can't tell (<paramref name="Unknown"/> says why), and then it can't be allowed.</param>
internal sealed record HeldMapping(string ProviderId, string At, string Mappings, string Group, int Level, string Role, bool Updates, IReadOnlyDictionary<Guid, string>? People, string? Unknown, bool Elsewhere = false);

/// <summary>
/// The group mappings that would make people Admins or Co-Admins through a SHIP that was just connected (C29 §6). They count
/// for nothing (<see cref="OidcProviderSettings.HeldGroups"/>) until an Admin has seen who gets the level and ticks it.
/// </summary>
internal static class HeldMappings
{
    public const string Changed = "Who is in this group, what it gives, or where people sign in changed meanwhile. Look at the list again.";

    // What the audit entry may take (AdminAudit cuts at 2000).
    private const int AuditedPeople = 1500;

    /// <summary>The held mappings with their people, for an Admin: of <paramref name="providerId"/>, or of every provider. Asks SHIP only when there are any that count.</summary>
    public static async Task<IReadOnlyList<HeldMapping>> ReadAsync(IServiceScopeFactory scopes, CurrentUser caller, string? providerId, CancellationToken cancellationToken)
    {
        if (!await OidcAdminActions.IsAdminAsync(scopes, caller, cancellationToken))
        {
            return [];
        }

        List<HeldMapping> held;
        Dictionary<string, string?> addresses;
        bool following;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            (held, addresses, following) = await SettingsSnapshot.ReadAsync(db, async () =>
            {
                var config = await OidcConfig.LoadAsync(store, cancellationToken);
                var providers = providerId is null ? [.. OidcPresets.All.Select(p => p.Id)] : new List<string> { providerId };
                var all = new List<HeldMapping>();
                foreach (var id in providers)
                {
                    all.AddRange(await HeldAsync(db, config, id, cancellationToken));
                }

                return (all, providers.ToDictionary(id => id, id => AddressOf(config, id)), await ShipMode.IsOnAsync(db, cancellationToken));
            }, cancellationToken);
        }

        if (held.Count == 0 || following)
        {
            return [.. held.Select(h => h with { Elsewhere = false, Unknown = "While HomePort takes its people from SHIP, the groups linked there decide, and no mapping counts." })];
        }

        ShipClaimValues values;
        await using (var scope = scopes.CreateAsyncScope())
        {
            values = scope.ServiceProvider.GetRequiredService<ShipClaimValues>();
        }

        var all = held.Where(h => h.Unknown is not null).ToList();
        foreach (var provider in held.Where(h => h.Unknown is null).GroupBy(h => h.ProviderId))
        {
            all.AddRange(await ResolveAllAsync(scopes, caller, provider, addresses[provider.Key], values, cancellationToken));
        }

        return all;
    }

    /// <summary>The mappings of <paramref name="providerId"/> to Admin and Co-Admin that count now, without their people. None while HomePort follows SHIP.</summary>
    public static async Task<IReadOnlyList<HeldMapping>> CountingAsync(HomePortDb db, SettingsStore store, string providerId, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        var provider = config.GetProvider(providerId);
        return await ShipMode.IsOnAsync(db, cancellationToken) || !(provider.ShouldUpdateGroups(config.Global) || config.Global.AutoCreateUsers) ? []
            : Describe(config, providerId, m => m.Level <= GroupLevels.CoAdmin && !provider.Holds(m.Group), await db.Groups.AsNoTracking().ToListAsync(cancellationToken));
    }

    /// <summary><paramref name="mappings"/> of one provider with their people, or why HomePort can't tell.</summary>
    public static async Task<IReadOnlyList<HeldMapping>> WithPeopleAsync(
        IServiceScopeFactory scopes, CurrentUser caller, string providerId, IReadOnlyList<HeldMapping> mappings, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var address = AddressOf(await OidcConfig.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken), providerId);
        return await ResolveAllAsync(scopes, caller, mappings, address, scope.ServiceProvider.GetRequiredService<ShipClaimValues>(), cancellationToken);
    }

    private static async Task<IReadOnlyList<HeldMapping>> ResolveAllAsync(
        IServiceScopeFactory scopes, CurrentUser caller, IEnumerable<HeldMapping> mappings, string? address, ShipClaimValues values, CancellationToken cancellationToken)
    {
        ShipSnapshot? snapshot = null;
        string? issuer = null, problem;
        try
        {
            (snapshot, issuer, problem, _) = await ShipDirectoryAdmin.ReadShipAsync(scopes, caller, cancellationToken, address);
        }
        catch (JsonException)
        {
            problem = await UnreadableAsync(scopes, cancellationToken);
        }

        return [.. mappings.Select(h => h.Unknown is not null ? h : snapshot is not null && issuer == address
            ? Resolve(snapshot, h, values)
            : h with { Unknown = problem ?? "HomePort doesn't read this SHIP's people, so it can't say who is in the group. Connect SHIP again with “People and groups”." })];
    }

    // What says where SHIP is can't be read, so there's nobody to ask about the people.
    private static async Task<string> UnreadableAsync(IServiceScopeFactory scopes, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var what = await ReadsAsync(() => store.GetAsync<ShipSettings>(ShipSettings.Section, cancellationToken)) is false ? "the settings of SHIP's homepage card"
            : await ReadsAsync(() => ShipAdmin.DockedUrlAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), store, cancellationToken)) is false ? "which apps are docked"
            : "the settings that say where SHIP is";
        return $"HomePort can't read {what} right now, so it can't ask SHIP who is in the group. Restore a backup from before.";

        static async Task<bool> ReadsAsync<T>(Func<Task<T>> read)
        {
            try
            {
                await read();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Lets one mapping count, for the people the Admin saw. SHIP is asked again first: with anybody else in the group, another
    /// level, other mappings, or another address, client or group claim, nothing changes.
    /// </summary>
    public static async Task<AdminError?> AllowAsync(
        IServiceScopeFactory scopes, CurrentUser caller, HeldMapping seen, Confirmation confirmation, CancellationToken cancellationToken)
    {
        if (!await OidcAdminActions.IsAdminAsync(scopes, caller, cancellationToken))
        {
            return new(StatusCodes.Status403Forbidden, OidcAdminActions.AdminOnly);
        }

        var providerId = seen.ProviderId;
        var now = (await ReadAsync(scopes, caller, providerId, cancellationToken)).FirstOrDefault(h => h.Group.Equals(seen.Group, StringComparison.OrdinalIgnoreCase));
        if (now is null || !Same(now, seen))
        {
            return new(StatusCodes.Status409Conflict, now?.Unknown ?? Changed);
        }

        var files = await SignInMethods.PrepareAsync(scopes, cancellationToken);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        return await AdminWrite.RunAsync(db, () => SignInMethods.KeepAnAdminWayInAsync(services, files, async () =>
        {
            var call = AdminCall.ForPage(services, caller) with { Confirmation = confirmation };
            if (await OidcAdminActions.CurrentGroupAsync(db, caller, call.Time.GetUtcNow().UtcDateTime, cancellationToken) != GroupLevels.Admin)
            {
                return new AdminError(StatusCodes.Status403Forbidden, OidcAdminActions.AdminOnly);
            }

            var config = await OidcConfig.LoadAsync(store, cancellationToken);
            if (config.Global.Damaged || config.GetProvider(providerId).Damaged)
            {
                return AdminWrite.Damaged;
            }

            if (!(await HeldAsync(db, config, providerId, cancellationToken)).Any(h => h == now with { People = null }))
            {
                return new AdminError(StatusCodes.Status409Conflict, Changed);
            }

            if (await call.ConfirmAsync(ConfirmGroup.SignIn, cancellationToken) is { } unconfirmed)
            {
                return unconfirmed;
            }

            // Inside the lock, and the same address and client as the list's: that list was SHIP's own.
            var provider = FormSnapshot.Copy(config.GetProvider(providerId));
            provider.HeldGroups = [.. provider.HeldGroups.Where(g => !g.Equals(now.Group, StringComparison.OrdinalIgnoreCase))];
            provider.HeldFor = provider.HeldGroups.Count == 0 ? null : provider.HeldFor;
            await store.SaveAsync(OidcProviderSettings.SectionFor(providerId), provider, cancellationToken);
            AdminAudit.Add(db, caller, call.Time, OidcAdminActions.AdminGroupsAction,
                $"{providerId}: \"{DockRules.Text(now.Group, 300)}\" counts again and gives the level {now.Role}. In it: {Audited(now.People!)}");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken), cancellationToken);
    }

    /// <summary>What an Admin is asked about the mappings that wait at another address, with the provider as it's saved now; null when the provider isn't on.</summary>
    public static Task<RightsQuestion?> QuestionAsync(IServiceScopeFactory scopes, string providerId, CancellationToken cancellationToken)
    {
        var preset = OidcPresets.Find(providerId)!;
        return OidcAdminRights.QuestionAsync(scopes, now => now.GetProvider(providerId) is var stored ? now.With(providerId, OidcAdminRights.AsSaved(preset, stored, stored, now.Global)) : now, cancellationToken);
    }

    /// <summary>
    /// Lets go of what <paramref name="question"/> named, after its yes: for when the address was changed without the provider's
    /// page, where there's nothing to save. Nothing changes when that would do anything else by now (<see cref="OidcAdminRights.NeedsAnotherYesAsync"/>).
    /// </summary>
    public static async Task<AdminError?> LetGoAsync(
        IServiceScopeFactory scopes, CurrentUser caller, string providerId, RightsQuestion question, Confirmation confirmation, CancellationToken cancellationToken)
    {
        var files = await SignInMethods.PrepareAsync(scopes, cancellationToken);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        return await AdminWrite.RunAsync(db, () => SignInMethods.KeepAnAdminWayInAsync(services, files, async () =>
        {
            var call = AdminCall.ForPage(services, caller) with { Confirmation = confirmation };
            if (await OidcAdminActions.CurrentGroupAsync(db, caller, call.Time.GetUtcNow().UtcDateTime, cancellationToken) != GroupLevels.Admin)
            {
                return new AdminError(StatusCodes.Status403Forbidden, OidcAdminActions.AdminOnly);
            }

            var config = await OidcConfig.LoadAsync(store, cancellationToken);
            if (config.Global.Damaged || config.GetProvider(providerId).Damaged)
            {
                return AdminWrite.Damaged;
            }

            var stored = config.GetProvider(providerId);
            var named = question.LetGo.Where(m => m.ProviderId == providerId).ToList();
            if (named.Count == 0 || await OidcAdminRights.NeedsAnotherYesAsync(
                    db, store, now => now.With(providerId, OidcAdminRights.AsSaved(OidcPresets.Find(providerId)!, stored, stored, now.Global)), question, cancellationToken))
            {
                return new AdminError(StatusCodes.Status409Conflict, OidcAdminActions.HeldChanged);
            }

            if (await call.ConfirmAsync(ConfirmGroup.SignIn, cancellationToken) is { } unconfirmed)
            {
                return unconfirmed;
            }

            var provider = FormSnapshot.Copy(stored);
            var hold = OidcAdminRights.HoldAfter(OidcPresets.Find(providerId)!, stored, stored, config.Global, g => named.Exists(m => m.Is(providerId, g)));
            (provider.HeldGroups, provider.HeldFor) = ([.. hold.Groups], hold.For);
            await store.SaveAsync(OidcProviderSettings.SectionFor(providerId), provider, cancellationToken);
            AdminAudit.Add(db, caller, call.Time, OidcAdminActions.AdminGroupsAction,
                $"{providerId}: group mappings that waited count at the new address: {string.Join(", ", named.Select(m => $"{m.Group} (level {m.Level})"))}");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken), cancellationToken);
    }

    /// <summary>Whether both say the same about the same people, by their names too: an Admin allows what they read.</summary>
    public static bool Same(HeldMapping a, HeldMapping b) =>
        a with { People = null } == b with { People = null } && a.People is not null && b.People is not null && a.People.Count == b.People.Count &&
        a.People.All(person => b.People.TryGetValue(person.Key, out var name) && name == person.Value);

    // Names and ids, as many as fit, and how many there are.
    internal static string Audited(IReadOnlyDictionary<Guid, string> people)
    {
        var listed = new List<string>();
        var length = 0;
        foreach (var (id, name) in people.OrderBy(p => p.Value, StringComparer.OrdinalIgnoreCase))
        {
            var text = $"{name} [{id}]";
            if ((length += text.Length + 2) > AuditedPeople)
            {
                break;
            }

            listed.Add(text);
        }

        var more = people.Count - listed.Count;
        return people.Count == 0 ? "nobody" : $"{DockRules.Number(people.Count)} {(people.Count == 1 ? "person" : "people")}: {string.Join(", ", listed)}{(more > 0 ? $" and {DockRules.Number(more)} more" : null)}";
    }

    // Without their people yet.
    private static async Task<IReadOnlyList<HeldMapping>> HeldAsync(HomePortDb db, OidcConfig config, string providerId, CancellationToken cancellationToken)
    {
        var provider = config.GetProvider(providerId);
        if (provider.HeldGroups.Count == 0)
        {
            return [];
        }

        return Describe(config, providerId, m => provider.Holds(m.Group), await db.Groups.AsNoTracking().ToListAsync(cancellationToken));
    }

    private static IReadOnlyList<HeldMapping> Describe(OidcConfig config, string providerId, Func<(string Group, int Level), bool> which, IReadOnlyList<Group> groups)
    {
        var provider = config.GetProvider(providerId);
        var preset = OidcPresets.Find(providerId)!;
        var at = OidcAdminRights.TargetText(preset, provider);
        // The list comes from SHIP's groups, so it says nothing about a level somebody gets from another claim.
        var elsewhere = OidcAdminRights.LetGo(preset, provider, provider).Count > 0;
        var unknown = elsewhere
                ? "It was held back for a SHIP at another address than this provider has now."
            : preset.GroupClaimFor(provider, config.Global) is var claim && claim != "groups"
                ? $"HomePort reads people's groups from “{DockRules.Text(claim, 100)}” here and not from SHIP's groups, so it can't say who gets this. Set the group claim to “groups” on the provider's page."
            : null;
        var mappings = GroupMapper.Format(provider.MappingTable(config.Global).OrderBy(m => m.Key, StringComparer.Ordinal).ToDictionary());
        return [.. OidcAdminRights.AllMappings(config, providerId, groups)
            .Where(which).Select(m => new HeldMapping(providerId, at, mappings, m.Group, m.Level, GroupLabels.Name(m.Level, groups), provider.ShouldUpdateGroups(config.Global), null, unknown, elsewhere))];
    }

    private static string? AddressOf(OidcConfig config, string providerId) =>
        OidcPresets.Find(providerId)?.DiscoveryUrlFor(config.GetProvider(providerId)) is { } discovery ? ShipSignIn.Origin(discovery) : null;

    /// <summary>Everyone in the SHIP groups that sign-in would find this mapping for, also through groups inside them.</summary>
    private static HeldMapping Resolve(ShipSnapshot snapshot, HeldMapping held, ShipClaimValues values)
    {
        // A helper group has no name, but its people may still be sent something for it.
        var all = snapshot.Groups.Values.Select(g => (Group: g, Values: values.Of(g))).ToList();
        if (all.Exists(g => g.Values is null) || !GroupMapper.TryParse(held.Mappings, out var mappings, out _))
        {
            return held with
            {
                Unknown = "SHIP doesn't say yet which of its groups this name stands for when people sign in, so HomePort can't be sure who gets the level, and doesn't guess. " +
                    "A later version of SHIP will say it. Until then give people their level under Users, or take people from SHIP and choose the group there.",
            };
        }

        // As sign-in finds it (OidcFlow), so nobody gets the level who isn't on the list. Somebody whose group another mapping finds
        // first waits for this one as well, and gets what that other one gives once this is let go.
        var table = GroupMapper.Table(mappings);
        bool IsThis(string key) => key.Equals(held.Group, StringComparison.OrdinalIgnoreCase);
        var own = table[held.Group];
        var groups = new List<ShipGroup>();
        foreach (var (group, sent) in all)
        {
            var found = sent!.Select(value => GroupMapper.Keys(table, value)).Where(keys => keys.Exists(IsThis)).Select(keys => keys[0]).ToList();
            if (found.Find(key => table[key] is var id && id != own && (id <= GroupLevels.CoAdmin || id < own)) is { } other)
            {
                return held with
                {
                    Unknown = $"SHIP sends a group that both this mapping and “{DockRules.Text(other, 100)}” find, and they give different levels. Give both the same level, or take one of them away.",
                };
            }

            if (found.Exists(key => table[key] == own))
            {
                groups.Add(group);
            }
        }

        if (groups.Count == 0)
        {
            return held with { Unknown = "SHIP doesn't show HomePort a group with this name, so HomePort can't say who is in it." };
        }

        var people = new Dictionary<Guid, string>();
        foreach (var group in groups)
        {
            var (state, members) = ShipPlanner.Resolve(snapshot, new ShipLevelLink { ShipGroupId = group.Id, Name = group.Name });
            if (state.Frozen)
            {
                return held with { Unknown = "SHIP doesn't show HomePort every group inside this one, so HomePort can't say who is in it." };
            }

            foreach (var person in members.Select(id => snapshot.People[id]).Where(p => !p.Removed))
            {
                // Other people's text in a question about trust: without anything that hides or turns letters around. One that can't be
                // shown that way goes by SHIP's id.
                var (name, username) = (DockRules.Text(person.DisplayName, 200), DockRules.Text(person.Username, 200) ?? person.Id.ToString());
                people[person.Id] = name is null || name == username ? username : $"{name} ({username})";
            }
        }

        return held with { People = people };
    }
}
