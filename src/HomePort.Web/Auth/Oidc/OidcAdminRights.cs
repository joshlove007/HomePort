using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin.Oidc;
using HomePort.Web.Homepage;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The question the single sign-on pages ask before a save that makes more people Admins or Co-Admins, as Directory groups
/// does. Only the question: the server confirms who's asking anyway.
/// </summary>
internal static class OidcAdminRights
{
    /// <summary>The question for saving what <paramref name="change"/> makes of the settings as they're stored now, or null.</summary>
    public static async Task<string?> QuestionAsync(IServiceScopeFactory scopes, Func<OidcConfig, OidcConfig> change, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        return await SettingsSnapshot.ReadAsync(db, () => QuestionAsync(db, store, change, cancellationToken), cancellationToken);
    }

    /// <summary>As above, inside the caller's own transaction or snapshot: the admin API refuses with it.</summary>
    public static async Task<string?> QuestionAsync(HomePortDb db, SettingsStore store, Func<OidcConfig, OidcConfig> change, CancellationToken cancellationToken)
    {
        // While HomePort follows SHIP, SHIP's groups decide and none of this counts.
        if (await ShipMode.IsOnAsync(db, cancellationToken))
        {
            return null;
        }

        var before = await OidcConfig.LoadAsync(store, cancellationToken);
        return Question(before, change(before), await db.Groups.AsNoTracking().ToListAsync(cancellationToken));
    }

    /// <summary>Who gets admin rights under <paramref name="after"/> but not under <paramref name="before"/>, over every provider that's on; null when nobody does.</summary>
    public static string? Question(OidcConfig before, OidcConfig after, IReadOnlyList<Group> groups)
    {
        var had = Grants(before, groups);
        var gained = Grants(after, groups).Select(grant => grant.Without(had)).Where(grant => grant.Existing || grant.New).ToList();
        var linked = LinksAdmins(before);
        var links = LinksAdmins(after).Where(l => !linked.Contains(l)).Select(l => l.Name).Distinct(StringComparer.Ordinal).ToList();
        if (gained.Count == 0 && links.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var (level, role) in new[] { (GroupLevels.Admin, "an Admin"), (GroupLevels.CoAdmin, "a Co-Admin") })
        {
            if (Names(gained.Where(g => g.Level == level && g.Existing)) is { } everyone)
            {
                parts.Add($"everyone in {everyone} becomes {role} at their next single sign-on");
            }

            if (Names(gained.Where(g => g.Level == level && !g.Existing && g.Group is not null)) is { } people)
            {
                parts.Add($"a new account for anyone in {people} starts as {role}");
            }

            if (gained.Any(g => g.Level == level && g.Group is null))
            {
                parts.Add($"a new account for anyone no mapping matches starts as {role}");
            }
        }

        if (links.Count > 0)
        {
            parts.Add($"whoever has an Admin's or Co-Admin's user name or email at {Join(links, "or")} can sign in as them");
        }

        var others = links.Count > 0 || gained.Any(g => g.Existing) ? string.Empty : " People who already have an account keep their group.";
        return $"With these settings, {Join(parts, "and")}.{others} Admins control all of HomePort and Co-Admins most of it: only confirm if you trust them with that.";
    }

    /// <summary>One way to admin rights: a provider's group, or no group for whoever no mapping matches.</summary>
    /// <param name="Source">The provider, where it's found and the claim: the same group name elsewhere is other people.</param>
    /// <param name="KeptOut">The mapped groups whose members don't get them this way, because that mapping gives them less.</param>
    /// <param name="Existing">Accounts that are there already get them too.</param>
    /// <param name="New">New accounts get them.</param>
    private sealed record Grant(string Source, HashSet<string> KeptOut, string? Group, int Level, bool Existing, bool New)
    {
        /// <summary>What's left of this when <paramref name="had"/> was already so.</summary>
        public Grant Without(List<Grant> had)
        {
            // One that kept people out who aren't kept out any more was for fewer people.
            var same = had.Where(g => g.Source == Source && string.Equals(g.Group, Group, StringComparison.OrdinalIgnoreCase) && g.Level <= Level &&
                g.KeptOut.IsSubsetOf(KeptOut)).ToList();
            return this with { Existing = Existing && !same.Exists(g => g.Existing), New = New && !same.Exists(g => g.New) };
        }
    }

    private static List<Grant> Grants(OidcConfig config, IReadOnlyList<Group> groups)
    {
        var grants = new List<Grant>();
        foreach (var (preset, provider) in config.UsableProviders())
        {
            var shared = config.Global;
            var place = Place(preset, provider);
            var claim = preset.GroupClaimFor(provider, shared);
            // As sign-in takes them: the provider's own, else the shared ones, and the first of two spellings.
            var mappings = (provider.GroupMappings is { Count: > 0 } own ? own : shared.GroupMappings ?? [])
                .GroupBy(m => m.Key.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select((same, at) => (Group: same.Key, Id: same.First().Value, At: at, Level: GroupMappingRows.GroupSignInGives(same.First().Value, shared.DefaultGroupId, groups))).ToList();
            // SHIP only sends groups when they're asked for.
            if (preset.Id == OidcPresets.Ship && !preset.ScopesFor(provider).Contains("groups"))
            {
                mappings = [];
            }

            foreach (var mapping in mappings)
            {
                // Who else is in another mapped group, as GroupMapper.Map decides: the largest id, the smallest, or the first
                // one the provider lists, which can be either.
                var less = KeptOut(mapping.Level, other => shared.GroupMappingMode switch
                {
                    OidcSettings.ModeLowest => other > mapping.Id,
                    OidcSettings.ModeHighest => other < mapping.Id,
                    _ => true,
                });
                Add(new($"{place}\n{claim}", less, mapping.Group, mapping.Level, provider.ShouldUpdateGroups(shared), shared.AutoCreateUsers));
            }

            var rest = GroupMappingRows.GroupSignInGives(null, shared.DefaultGroupId, groups);
            Add(new(place, KeptOut(rest, _ => true), null, rest, Existing: false, shared.AutoCreateUsers));

            HashSet<string> KeptOut(int level, Func<int, bool> wins) =>
                mappings.Where(m => m.Level > level && wins(m.Id)).Select(m => $"{claim}\n{m.Group}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return grants;

        void Add(Grant grant)
        {
            if (GroupLevels.Allows(grant.Level, GroupLevels.CoAdmin))
            {
                grants.Add(grant);
            }
        }
    }

    /// <summary>
    /// The providers that link Admin and Co-Admin accounts by themselves (<see cref="OidcProviderSettings.LinkAdmins"/>), and
    /// whether by what an unverified user name or email says too.
    /// </summary>
    private static HashSet<(string Place, bool AnyName, string Name)> LinksAdmins(OidcConfig config)
    {
        var links = new HashSet<(string Place, bool AnyName, string Name)>();
        foreach (var (preset, provider) in config.UsableProviders().Where(p => p.Settings.LinkAdmins))
        {
            links.Add((Place(preset, provider), false, preset.DefaultName));
            if (provider.TrustUsernames && preset.LoginClaim is null)
            {
                links.Add((Place(preset, provider), true, preset.DefaultName));
            }
        }

        return links;
    }

    /// <summary>
    /// The providers that <paramref name="after"/> points at another address or client than <paramref name="before"/>, or
    /// that people can sign in with now and couldn't before. Whoever runs one says who somebody is.
    /// </summary>
    public static List<string> NewlyTrusted(OidcConfig before, OidcConfig after)
    {
        var names = new List<string>();
        foreach (var preset in OidcPresets.All)
        {
            var (old, next) = (before.GetProvider(preset.Id), after.GetProvider(preset.Id));
            var pointed = next.DiscoveryUrl.Trim().Length + next.TenantId.Trim().Length + next.ClientId.Trim().Length > 0 && Target(preset, old) != Target(preset, next);
            if (pointed || (after.IsUsable(preset.Id) && !before.IsUsable(preset.Id)))
            {
                names.Add(preset.NameFor(next));
            }
        }

        return names;

        static (string?, string, string) Target(OidcPreset preset, OidcProviderSettings provider) =>
            (preset.DiscoveryUrlFor(provider), provider.TenantId.Trim(), provider.ClientId.Trim());
    }

    private static string Place(OidcPreset preset, OidcProviderSettings provider) => $"{preset.Id}\n{provider.DiscoveryUrl.Trim()}\n{provider.TenantId.Trim()}";

    private static string? Names(IEnumerable<Grant> grants)
    {
        var names = grants.Select(g => g.Group!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(name => $"\"{name}\"").ToList();
        return names.Count == 0 ? null : Join(names, "or");
    }

    private static string Join(List<string> items, string last) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} {last} {items[^1]}";
}
