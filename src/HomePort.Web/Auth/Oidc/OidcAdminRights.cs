using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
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
        var gained = Gains(before, after, groups);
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

    private static (string?, string, string) Target(OidcPreset preset, OidcProviderSettings provider)
    {
        // Microsoft's tenant ID is the same however it's written, as sign-in compares it (OidcIdentity). Without an address of its own it's in the address too.
        var tenant = preset.IsEntra && Guid.TryParse(provider.TenantId, out var id) ? id.ToString() : provider.TenantId.Trim();
        var address = preset.DiscoveryUrlFor(new OidcProviderSettings { DiscoveryUrl = provider.DiscoveryUrl, TenantId = tenant, ClientId = provider.ClientId });
        return (Canonical(address), tenant, provider.ClientId.Trim());
    }

    /// <summary>Whether both lead to the same address, tenant and client.</summary>
    public static bool SameTarget(OidcPreset preset, OidcProviderSettings a, OidcProviderSettings b) => Target(preset, a) == Target(preset, b);

    // As it's requested (CredentialBindings compares it so too): the host without case or default port, the path and query as they are.
    private static string? Canonical(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : address;

    /// <summary>
    /// What an Admin trusted <paramref name="stored"/> with goes off when <paramref name="next"/> has another address, tenant or
    /// client: that was about the provider there. What the same save turns on anew stays on. Pinned keys stay too, they only refuse.
    /// </summary>
    /// <param name="loaded">
    /// What the form started from. Somebody else may have saved the new address since, which switched this off: a form from
    /// before that only still says on, nobody chose it for the new one.
    /// </param>
    /// <returns>What went off, in the page's words.</returns>
    public static IReadOnlyList<string> ForgetTrust(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings next, OidcProviderSettings? loaded = null)
    {
        var moved = Moved(stored);
        var stale = loaded is not null && Moved(loaded);
        if (!moved && !stale)
        {
            return [];
        }

        // From no address or no client at all it's a first setup, which keeps the defaults: there was nobody to trust yet.
        bool Moved(OidcProviderSettings from) =>
            Target(preset, from) != Target(preset, next) && preset.DiscoveryUrlFor(from) is not null && from.ClientId.Trim().Length > 0;

        bool Carried(Func<OidcProviderSettings, bool> on) => on(next) && (on(stored) ? moved : stale && on(loaded!));

        var off = new List<string>();
        if (Carried(p => p.TrustProviderTwoFactor))
        {
            next.TrustProviderTwoFactor = false;
            off.Add("trusting its two-factor");
        }

        if (Carried(p => p.LinkAdmins))
        {
            next.LinkAdmins = false;
            off.Add("linking Admin and Co-Admin accounts automatically");
        }

        if (Carried(p => p.TrustUsernames))
        {
            next.TrustUsernames = false;
            // These providers have a claim of their own for it, and no switch.
            if (preset.LoginClaim is null)
            {
                off.Add("linking people by their user name");
            }
        }

        // SHIP's is the suite's own, the same for every SHIP.
        if ((next.TwoFactorAcr ?? string.Empty).Trim() is { Length: > 0 } acr && !(preset.Id == OidcPresets.Ship && acr == ShipMode.SecondStepAcr) &&
            Carried(p => p.TwoFactorAcr?.Trim() == acr))
        {
            next.TwoFactorAcr = string.Empty;
            off.Add("the acr value that means multi-factor");
        }

        return off;
    }

    /// <summary>What saving <paramref name="form"/> over <paramref name="stored"/> would switch off (<see cref="ForgetTrust"/>).</summary>
    public static IReadOnlyList<string> WouldForget(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings form, OidcProviderSettings? loaded = null) =>
        Target(preset, stored) == Target(preset, form) && (loaded is null || Target(preset, loaded) == Target(preset, form))
            ? []
            : ForgetTrust(preset, stored, FormSnapshot.Copy(form), loaded);

    // What ForgetTrust reads and writes, as SettingsStore names it.
    private static readonly string[] TrustProperties =
        ["discoveryUrl", "tenantId", "clientId", "trustProviderTwoFactor", "linkAdmins", "trustUsernames", "twoFactorAcr"];

    /// <summary>
    /// <see cref="ForgetTrust(OidcPreset, OidcProviderSettings, OidcProviderSettings, OidcProviderSettings?)"/> for whoever writes a settings
    /// section itself (the config API, the Organizr import): from <paramref name="saved"/> to <paramref name="next"/>, which is changed.
    /// Any other section than a provider's stays as it is.
    /// </summary>
    public static IReadOnlyList<string> ForgetTrust(string section, JsonObject saved, JsonObject next)
    {
        if (OidcPresets.All.FirstOrDefault(p => OidcProviderSettings.SectionFor(p.Id) == section) is not { } preset ||
            Read(saved) is not { } stored || Read(next) is not { } provider)
        {
            return [];
        }

        var off = ForgetTrust(preset, stored, provider);
        if (off.Count > 0 || stored.TrustUsernames != provider.TrustUsernames)
        {
            next["trustProviderTwoFactor"] = provider.TrustProviderTwoFactor;
            next["linkAdmins"] = provider.LinkAdmins;
            next["trustUsernames"] = provider.TrustUsernames;
            next["twoFactorAcr"] = provider.TwoFactorAcr;
        }

        return off;

        // Only these: a value somewhere else that doesn't fit doesn't matter here. With one of these unreadable nobody signs in with it.
        static OidcProviderSettings? Read(JsonObject values)
        {
            var some = new JsonObject(values.Where(v => v.Value is not null && TrustProperties.Contains(v.Key, StringComparer.OrdinalIgnoreCase))
                .Select(v => KeyValuePair.Create(v.Key, (JsonNode?)v.Value!.DeepClone())));
            try
            {
                return (OidcProviderSettings?)SettingsStore.Deserialize(some.ToJsonString(), typeof(OidcProviderSettings));
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>The import's side of it: the note for its report, or null.</summary>
    public static string? ForgetForImport(string section, JsonObject saved, JsonObject merged) => ForgetTrust(section, saved, merged) is { Count: > 0 } off
        ? $"{section}: switched off {Listed(off)}, because you trusted that at another address, tenant or client than Organizr's. Turn it on again on the provider's page if you trust this one too."
        : null;

    /// <summary><paramref name="form"/> as a save over <paramref name="stored"/> leaves it.</summary>
    public static OidcProviderSettings AsSaved(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings form)
    {
        var saved = FormSnapshot.Copy(form);
        ForgetTrust(preset, stored, saved);
        return saved;
    }

    /// <summary>The names from <see cref="ForgetTrust"/> as a list in a sentence.</summary>
    public static string Listed(IReadOnlyList<string> off) => Join([.. off], "and");

    /// <summary>People who get admin rights they didn't have before.</summary>
    /// <param name="Group">Their mapped group, or null for whoever no mapping matches.</param>
    /// <param name="Existing">Accounts that are there already get them too.</param>
    /// <param name="New">New accounts get them.</param>
    private sealed record Gain(string? Group, int Level, bool Existing, bool New);

    /// <summary>What a provider makes of somebody's groups, as sign-in does.</summary>
    private sealed record Rules(
        (string, string?, string, string, bool) Where, string Claim, Dictionary<string, int> Table, string Mode, bool Updates, bool Creates, bool ByName, bool ByEmail, bool ByAnyEmail,
        bool AsksName, bool AsksEmail, Func<int?, int> Level)
    {
        public static Rules Of(OidcPreset preset, OidcProviderSettings provider, OidcSettings shared, IReadOnlyList<Group> groups) => new(
            Place(preset, provider), preset.GroupClaimFor(provider, shared),
            // The provider's own mappings, else the shared ones. SHIP only sends its groups when they're asked for; another claim has nothing to do with that.
            preset.Id == OidcPresets.Ship && preset.GroupClaimFor(provider, shared) == "groups" && !preset.ScopesFor(provider).Contains("groups") ? []
                : GroupMapper.Table(provider.GroupMappings is { Count: > 0 } own ? own : shared.GroupMappings ?? []),
            shared.GroupMappingMode, provider.ShouldUpdateGroups(shared), shared.AutoCreateUsers,
            Names(preset, provider), shared.LinkExistingUsers, shared.LinkExistingUsers && TrustsNames(preset, provider),
            preset.ScopesFor(provider).Contains(NameScope), preset.ScopesFor(provider).Contains(EmailScope),
            mapped => GroupMappingRows.GroupSignInGives(mapped, shared.DefaultGroupId, groups));

        /// <summary>The level an account that's there gets, or null when it keeps its own.</summary>
        public int? ForExisting(int? mapped) => Updates && mapped is not null ? Level(mapped) : null;

        /// <summary>The level a new account starts at, or null when nobody gets one.</summary>
        public int? ForNew(int? mapped) => Creates ? Level(mapped) : null;

        /// <summary>A first sign-in finds accounts here that it doesn't find under <paramref name="other"/>, by user name or email.</summary>
        public bool FindsMoreThan(Rules other) => (ByName && (!other.ByName || (AsksName && !other.AsksName))) || FindsMoreByEmailThan(other);

        private bool FindsMoreByEmailThan(Rules other) => (ByEmail && (!other.ByEmail || (AsksEmail && !other.AsksEmail))) || (ByAnyEmail && !other.ByAnyEmail);

        /// <summary>
        /// Somebody whose first sign-in found an account under <paramref name="old"/>, or was refused over a name that's taken,
        /// can get a new account here: an email isn't looked at any more, or the new account's name comes from something else.
        /// </summary>
        public bool StartsMoreThan(Rules old) => old.FindsMoreByEmailThan(this) || AsksName != old.AsksName || (old.AsksEmail && !AsksEmail);
    }

    // What a first sign-in finds an account by, as OidcIdentity.From trusts it.
    private static bool Names(OidcPreset preset, OidcProviderSettings provider) => preset.LoginClaim is not null || provider.TrustUsernames;

    private static bool TrustsNames(OidcPreset preset, OidcProviderSettings provider) => preset.LoginClaim is null && provider.TrustUsernames;

    private const string NameScope = "profile";

    private const string EmailScope = "email";

    // Scopes that by their own definition say nothing about groups.
    private static readonly string[] PlainScopes = ["openid", NameScope, EmailScope, "address", "phone", "offline_access"];

    private static IEnumerable<string> MoreScopes(OidcPreset preset, OidcProviderSettings provider) => preset.ScopesFor(provider).Except(PlainScopes, StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="next"/> can hear of groups that <paramref name="old"/> didn't: Entra can be asked for groups the
    /// sign-in left out, and another scope can bring some.
    /// </summary>
    private static bool HearsMore(OidcPreset preset, OidcProviderSettings next, OidcProviderSettings old) =>
        (preset.IsEntra && old.IdTokenOnly && !next.IdTokenOnly) ||
        MoreScopes(preset, next).Except(preset.ScopesFor(old), StringComparer.Ordinal).Any();

    /// <summary>
    /// Compares what everybody would become before and after, with sign-in's own mapping. One or two groups are enough to
    /// show any gain: the one that decides afterwards, and one that kept somebody out before.
    /// </summary>
    private static List<Gain> Gains(OidcConfig before, OidcConfig after, IReadOnlyList<Group> groups)
    {
        var gains = new List<Gain>();
        foreach (var (preset, provider) in after.UsableProviders())
        {
            var next = Rules.Of(preset, provider, after.Global, groups);
            // Another address is other people. So are the same group names in another claim, whose groups there can be anything.
            var was = before.GetProvider(preset.Id);
            var old = before.IsUsable(preset.Id) ? Rules.Of(preset, was, before.Global, groups) : null;
            // Entra refuses whoever is in more groups than it can list until HomePort can ask for them, so they're new too.
            old = old?.Where == next.Where && !(preset.IsEntra && HearsMore(preset, provider, was)) ? old : null;
            var sameClaim = old is not null && string.Equals(old.Claim, next.Claim, StringComparison.Ordinal) && !HearsMore(preset, provider, was);
            // The other way round nobody's groups may be heard any more, and then they're one of "everybody else".
            var mayLose = sameClaim && HearsMore(preset, was, provider);
            var (findsMore, foundMore) = (old is not null && next.FindsMoreThan(old), old is not null && next.StartsMoreThan(old));
            var worstNew = old is null || !old.Creates ? (int?)null : old.Table.Values.Select(id => old.Level(id)).Append(old.Level(null)).Max();

            var values = Values(next.Table.Keys.Concat(sameClaim ? old!.Table.Keys : []));
            var known = values is not null;
            var each = (values ?? [.. next.Table.Keys])
                .Select(value => (Is: GroupMapper.Find(next.Table, value), Was: sameClaim ? GroupMapper.Find(old!.Table, value)?.Id : null))
                .Select(v => (v.Is?.Key, Is: v.Is?.Id, v.Was)).Distinct().ToList();
            var others = each.Select(v => (v.Is, v.Was)).Distinct().ToList();

            // Nobody's groups, then each one alone, and with another before or after it.
            Compare(null, null, null);
            foreach (var one in each)
            {
                Compare(one.Key, one.Is, one.Was);
                if (mayLose)
                {
                    Compare(null, null, one.Was);
                }

                if (one.Is is not { } decides || !Privileged(next.Level(decides)))
                {
                    continue;
                }

                foreach (var other in others)
                {
                    foreach (var (first, second) in new[] { ((one.Is, one.Was), other), (other, (one.Is, one.Was)) })
                    {
                        if (GroupMapper.Pick([first.Item1, second.Item1], next.Mode) == decides)
                        {
                            Compare(one.Key, decides, old is null ? null : GroupMapper.Pick([first.Item2, second.Item2], old.Mode));
                        }
                    }
                }
            }

            void Compare(string? group, int? mapped, int? had)
            {
                var hadExisting = known && sameClaim ? old!.ForExisting(had) : null;
                var hadNew = known && sameClaim ? old!.ForNew(had) : known ? worstNew : null;
                // An account that a first sign-in starts to find had nothing of this. One it stops to find gives way to a new
                // account, and that one may have been an Admin's, which refuses the sign-in.
                var existing = Gained(next.ForExisting(mapped), findsMore ? null : hadExisting);
                var fresh = Gained(next.ForNew(mapped), hadNew) || (foundMore && Gained(next.ForNew(mapped), null));
                if (existing || fresh)
                {
                    gains.Add(new(mapped is null ? null : group, next.Level(mapped), existing, fresh));
                }
            }
        }

        // One line for a group, whichever way its people get there.
        return [.. gains.GroupBy(gain => (Group: gain.Group?.ToUpperInvariant(), gain.Level))
            .Select(same => same.First() with { Existing = same.Any(gain => gain.Existing), New = same.Any(gain => gain.New) })];

        static bool Privileged(int level) => GroupLevels.Allows(level, GroupLevels.CoAdmin);

        static bool Gained(int? now, int? had) => now is { } level && Privileged(level) && !(had <= level);
    }

    /// <summary>More than this many ways to write the mapped groups aren't compared: every mapping to admin rights is asked about then.</summary>
    private const int MaxValues = 5000;

    /// <summary>
    /// Every kind of group value that <paramref name="keys"/> tell apart, or null when that's too many. A provider may send one
    /// group as <c>/guests/admins</c>, <c>DOMAIN\admins</c> or <c>admins@example.com</c>, and the most specific mapping counts
    /// (<see cref="GroupMapper.Variants"/>). So the parts around the same name are combined in every way.
    /// </summary>
    private static List<string>? Values(IEnumerable<string> keys)
    {
        var all = keys.Where(key => key.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = new HashSet<string>(all, StringComparer.OrdinalIgnoreCase);
        foreach (var same in all.Select(Parts).GroupBy(parts => parts.Name, StringComparer.OrdinalIgnoreCase))
        {
            var (paths, domains, ends) = (Ways(same.Select(p => p.Path)), Ways(same.Select(p => p.Domain)), Ways(same.Select(p => p.End)));
            if (values.Count + ((long)paths.Count * domains.Count * ends.Count) > MaxValues)
            {
                return null;
            }

            values.UnionWith(from path in paths from domain in domains from end in ends select path + domain + same.Key + end);
        }

        return [.. values];

        static List<string> Ways(IEnumerable<string> parts) => [.. parts.Append(string.Empty).Distinct(StringComparer.OrdinalIgnoreCase)];

        static (string Path, string Domain, string Name, string End) Parts(string key)
        {
            var name = key.LastIndexOf('/') + 1;
            var (path, rest) = (key[..name], key[name..]);
            var domain = rest.LastIndexOf('\\') + 1;
            var (prefix, tail) = (rest[..domain], rest[domain..]);
            var at = tail.IndexOf('@', StringComparison.Ordinal);
            return at < 0 ? (path, prefix, tail, string.Empty) : (path, prefix, tail[..at], tail[at..]);
        }
    }

    /// <summary>
    /// The providers that link Admin and Co-Admin accounts by themselves (<see cref="OidcProviderSettings.LinkAdmins"/>), once
    /// for each thing they're found by: the user name, a verified email, and an email nobody verified. Asking for one of them,
    /// or asking Entra about people in too many groups, lets in some who weren't found before.
    /// </summary>
    private static HashSet<((string, string?, string, string, bool) Place, string By, string Name)> LinksAdmins(OidcConfig config)
    {
        var links = new HashSet<((string, string?, string, string, bool) Place, string By, string Name)>();
        foreach (var (preset, provider) in config.UsableProviders().Where(p => p.Settings.LinkAdmins))
        {
            var (byName, byEmail, scopes) = (Names(preset, provider), config.Global.LinkExistingUsers, preset.ScopesFor(provider));
            string[] more = preset.IsEntra && !provider.IdTokenOnly ? [string.Empty, .. MoreScopes(preset, provider)] : [];
            foreach (var (by, on) in new[]
            {
                ("name", byName), ("name asked for", byName && scopes.Contains(NameScope)),
                ("email", byEmail), ("email asked for", byEmail && scopes.Contains(EmailScope)),
                ("any email", byEmail && TrustsNames(preset, provider)),
            }.Concat(more.Select(scope => ("too many groups " + scope, byName || byEmail))))
            {
                if (on)
                {
                    links.Add((Place(preset, provider), by, preset.DefaultName));
                }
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
    }

    // Somewhere else there are other people. The client counts too: a provider may let others in there, with other groups. So
    // does pinning keys: then only the signed token says who somebody is, and without it the unsigned answer wins.
    private static (string, string?, string, string, bool) Place(OidcPreset preset, OidcProviderSettings provider)
    {
        var (url, tenant, client) = Target(preset, provider);
        return (preset.Id, url, tenant, client, !preset.IsEntra && provider.PinnedKeys.Count > 0);
    }

    private static string? Names(IEnumerable<Gain> gains)
    {
        var names = gains.Select(g => g.Group!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(name => $"\"{name}\"").ToList();
        return names.Count == 0 ? null : Join(names, "or");
    }

    private static string Join(List<string> items, string last) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} {last} {items[^1]}";
}
