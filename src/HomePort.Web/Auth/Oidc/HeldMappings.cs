using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using HomePort.Web.Homepage;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>A mapping that waits for an Admin: what it would give, and to whom. Also one that was given a lower level since.</summary>
/// <param name="Role">The name of the HomePort group it stands for.</param>
/// <param name="Updates">People who have an account get the level too, at their next sign-in. Otherwise only new accounts do.</param>
/// <param name="People">Everyone in the group now, by SHIP's ids; null when HomePort can't tell (<paramref name="Unknown"/> says why), and then it can't be allowed.</param>
internal sealed record HeldMapping(string ProviderId, string Group, int Level, string Role, bool Updates, IReadOnlyDictionary<Guid, string>? People, string? Unknown);

/// <summary>
/// The group mappings that would make people Admins or Co-Admins through a SHIP that was just connected (C29 §6). They count
/// for nothing (<see cref="OidcProviderSettings.HeldGroups"/>) until an Admin has seen who gets the level and ticks it.
/// </summary>
internal static class HeldMappings
{
    public const string Changed = "Who is in this group, or what it gives, changed meanwhile. Look at the list again.";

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
            return [.. held.Select(h => h with { Unknown = "While HomePort takes its people from SHIP, the groups linked there decide, and no mapping counts." })];
        }

        var all = new List<HeldMapping>();
        foreach (var provider in held.GroupBy(h => h.ProviderId))
        {
            var (snapshot, issuer, problem, _) = await ShipDirectoryAdmin.ReadShipAsync(scopes, caller, cancellationToken, addresses[provider.Key]);
            all.AddRange(provider.Select(h => snapshot is not null && issuer == addresses[provider.Key]
                ? Resolve(snapshot, h)
                : h with { Unknown = problem ?? "HomePort doesn't read this SHIP's people, so it can't say who is in the group." }));
        }

        return all;
    }

    /// <summary>
    /// Lets one mapping count, for the people the Admin saw. SHIP is asked again first: with anybody else in the group, or
    /// another level, nothing changes.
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
            if (!(await HeldAsync(db, config, providerId, cancellationToken)).Any(h => h == now with { People = null }))
            {
                return new AdminError(StatusCodes.Status409Conflict, Changed);
            }

            if (await call.ConfirmAsync(ConfirmGroup.SignIn, cancellationToken) is { } unconfirmed)
            {
                return unconfirmed;
            }

            var provider = FormSnapshot.Copy(config.GetProvider(providerId));
            provider.HeldGroups = [.. (provider.HeldGroups ?? []).Where(g => !g.Equals(now.Group, StringComparison.OrdinalIgnoreCase))];
            await store.SaveAsync(OidcProviderSettings.SectionFor(providerId), provider, cancellationToken);
            AdminAudit.Add(db, caller, call.Time, OidcAdminActions.AdminGroupsAction,
                $"{providerId}: \"{now.Group}\" ({now.People!.Count} people) counts again and gives the level {now.Role}");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken), cancellationToken);
    }

    private static bool Same(HeldMapping a, HeldMapping b) =>
        a.Level == b.Level && a.Updates == b.Updates && a.People is not null && b.People is not null && a.People.Keys.ToHashSet().SetEquals(b.People.Keys);

    // Without their people yet.
    private static async Task<IReadOnlyList<HeldMapping>> HeldAsync(HomePortDb db, OidcConfig config, string providerId, CancellationToken cancellationToken)
    {
        var provider = config.GetProvider(providerId);
        if (provider.HeldGroups is not { Count: > 0 })
        {
            return [];
        }

        var groups = await db.Groups.AsNoTracking().ToListAsync(cancellationToken);
        return [.. OidcAdminRights.AllMappings(config, providerId, groups)
            .Where(m => provider.Holds(m.Group)).Select(m => new HeldMapping(providerId, m.Group, m.Level, GroupLabels.Name(m.Level, groups), provider.ShouldUpdateGroups(config.Global), null, null))];
    }

    private static string? AddressOf(OidcConfig config, string providerId) =>
        OidcPresets.Find(providerId)?.DiscoveryUrlFor(config.GetProvider(providerId)) is { } discovery ? ShipSignIn.Origin(discovery) : null;

    /// <summary>Everyone in the SHIP groups that sign-in would find this mapping for, also through groups inside them.</summary>
    private static HeldMapping Resolve(ShipSnapshot snapshot, HeldMapping held)
    {
        var groups = snapshot.Groups.Values.Where(g => g is { Hidden: false, Name: { } name } && GroupMapper.Variants(name).Contains(held.Group, StringComparer.OrdinalIgnoreCase)).ToList();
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
