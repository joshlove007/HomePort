using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Admin.Oidc;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>A mapping that stops waiting for an Admin (<see cref="OidcProviderSettings.HeldGroups"/>), and the level it gives then.</summary>
internal sealed record LetGoMapping(string ProviderId, string Group, int Level)
{
    public bool Is(string providerId, string group) => ProviderId == providerId && Group.Equals(group, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What an Admin is asked, and which waiting mappings its words name: a yes is about those and no others.</summary>
/// <param name="Effect">Everything the words come from, for every provider they're about. A yes counts only while it's the same (<see cref="OidcAdminRights.NeedsAnotherYesAsync"/>).</param>
internal sealed record RightsQuestion(string Text, IReadOnlyList<LetGoMapping> LetGo, string Effect);

/// <summary>
/// The question the single sign-on pages ask before a save that can make more people Admins or Co-Admins, as Directory groups
/// does. Only the question: the server confirms who's asking anyway.
/// </summary>
internal static class OidcAdminRights
{
    /// <summary>The question for saving what <paramref name="change"/> makes of the settings as they're stored now, or null.</summary>
    public static async Task<RightsQuestion?> QuestionAsync(IServiceScopeFactory scopes, Func<OidcConfig, OidcConfig> change, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        return await SettingsSnapshot.ReadAsync(db, () => QuestionAsync(db, store, change, cancellationToken), cancellationToken);
    }

    /// <summary>As above, inside the caller's own transaction or snapshot: the admin API refuses with it.</summary>
    /// <param name="whileFollowing">Also asks while HomePort follows SHIP: for a token, which isn't there when that stops.</param>
    public static async Task<RightsQuestion?> QuestionAsync(
        HomePortDb db, SettingsStore store, Func<OidcConfig, OidcConfig> change, CancellationToken cancellationToken, bool whileFollowing = false)
    {
        var before = await OidcConfig.LoadAsync(store, cancellationToken);
        return await QuestionAsync(db, before, change(before), cancellationToken, whileFollowing);
    }

    /// <summary>As above, for whoever has both: the settings from before and as they are after the change.</summary>
    public static async Task<RightsQuestion?> QuestionAsync(HomePortDb db, OidcConfig before, OidcConfig after, CancellationToken cancellationToken, bool whileFollowing = false)
    {
        // While HomePort follows SHIP, SHIP's groups decide and none of this counts until that stops. A mapping that waits is only
        // let go by an answer, so that's asked now too.
        if (!whileFollowing && await ShipMode.IsOnAsync(db, cancellationToken) &&
            OidcPresets.All.All(p => before.GetProvider(p.Id).HeldGroups is not { Count: > 0 } held || held.All(after.GetProvider(p.Id).Holds)))
        {
            return null;
        }

        return Ask(before, after, await db.Groups.AsNoTracking().ToListAsync(cancellationToken));
    }

    /// <summary>The words of <see cref="Ask"/>.</summary>
    public static string? Question(OidcConfig before, OidcConfig after, IReadOnlyList<Group> groups) => Ask(before, after, groups)?.Text;

    /// <summary>
    /// Who gets admin rights under <paramref name="after"/>, when getting there from <paramref name="before"/> can give them to
    /// somebody new: for every provider that's on, any change to who is found, to their groups or to what those give, except
    /// the few that can't raise anyone (<see cref="RaisesNobody"/>). Every mapping that stops waiting is named too, whatever it gives and
    /// whether or not the provider is asked for its groups: sign-in goes by what it sends. Null when there's nothing to ask.
    /// </summary>
    public static RightsQuestion? Ask(OidcConfig before, OidcConfig after, IReadOnlyList<Group> groups)
    {
        var asked = new List<(string Provider, Rules Rules)>();
        var letGo = new List<LetGoMapping>();
        var unsaid = new List<LetGoMapping>();
        var effects = new List<string>();
        foreach (var (preset, provider) in after.UsableProviders())
        {
            var next = Rules.Of(preset, provider, after.Global, groups);
            var old = before.IsUsable(preset.Id) ? Rules.Of(preset, before.GetProvider(preset.Id), before.Global, groups) : null;
            if (next.GivesRights && (old is null || !RaisesNobody(old, next)))
            {
                asked.Add((preset.DefaultName, next));
            }

            var was = before.GetProvider(preset.Id);
            foreach (var (group, level) in was.HeldGroups is { Count: > 0 } ? AllMappings(after, preset.Id, groups).Where(m => was.Holds(m.Group) && !provider.Holds(m.Group)) : [])
            {
                letGo.Add(new(preset.Id, group, level));
                if (asked.Count == 0 || asked[^1].Rules != next || !next.Mapped.Contains((group, level)))
                {
                    unsaid.Add(letGo[^1]);
                }
            }

            if ((asked.Count > 0 && asked[^1].Rules == next) || letGo.Exists(m => m.ProviderId == preset.Id))
            {
                // With every mapping, as sign-in goes by what it's sent, and which of them go on waiting.
                effects.Add(Rules.Of(preset, provider, after.Global, groups, withHeld: true).Describe(provider.Holds));
            }
        }

        if (asked.Count == 0 && letGo.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        var mapped = asked.SelectMany(a => a.Rules.Mapped.Select(m => (m.Group, m.Level, a.Rules.Updates))).ToList();
        foreach (var (level, role) in new[] { (GroupLevels.Admin, "an Admin"), (GroupLevels.CoAdmin, "a Co-Admin") })
        {
            if (Names(mapped.Where(m => m.Level == level && m.Updates).Select(m => m.Group)) is { } everyone)
            {
                parts.Add($"everyone in {everyone} becomes {role} at their next single sign-on");
            }

            if (Names(mapped.Where(m => m.Level == level && !m.Updates).Select(m => m.Group)) is { } people)
            {
                parts.Add($"a new account for anyone in {people} starts as {role}");
            }

            if (asked.Any(a => a.Rules.Creates && a.Rules.Default == level))
            {
                parts.Add($"a new account for anyone no mapping matches starts as {role}");
            }
        }

        var links = asked.Where(a => a.Rules.LinksAdmins).Select(a => a.Provider).Distinct(StringComparer.Ordinal).ToList();
        if (links.Count > 0)
        {
            parts.Add($"whoever has an Admin's or Co-Admin's user name or email at {Join(links, "or")} can sign in as them");
        }

        foreach (var level in unsaid.GroupBy(m => m.Level).OrderBy(g => g.Key))
        {
            parts.Add($"the mapping of {Join([.. level.Select(m => $"\"{m.Group}\"").Distinct(StringComparer.OrdinalIgnoreCase)], "and")} to {GroupLabels.Name(level.Key, groups)}, which waited for an Admin, counts from now on");
        }

        if (asked.Count == 0 && !letGo.Exists(m => Privileged(m.Level)))
        {
            return Question($"With these settings, {Join(parts, "and")}. Only confirm if that's meant.");
        }

        var others = links.Count > 0 || unsaid.Count > 0 || mapped.Any(m => m.Updates) ? string.Empty : " People who already have an account keep their group.";
        return Question($"With these settings, {Join(parts, "and")}.{others} Admins control all of HomePort and Co-Admins most of it: only confirm if you trust them with that.");

        RightsQuestion Question(string text) => new(text, letGo, JsonSerializer.Serialize<string[]>([text, .. effects]));
    }

    /// <summary>
    /// For every save that can change who gets a level, inside its write: whether <paramref name="change"/> has to be asked about,
    /// from the settings as they are by now, and <paramref name="agreed"/> wasn't that question. Somebody may have let a mapping
    /// go or switched on group updates, say, while the question or the code was open, also when there was nothing to ask at first.
    /// Everything is compared, not only the mappings that wait. Nothing may be saved then (<see cref="OidcAdminActions.HeldChanged"/>).
    /// </summary>
    /// <param name="change">What the save writes, and nothing else.</param>
    /// <param name="agreed">The question an Admin said yes to, or null when nothing was asked.</param>
    public static async Task<bool> NeedsAnotherYesAsync(
        HomePortDb db, SettingsStore store, Func<OidcConfig, OidcConfig> change, RightsQuestion? agreed, CancellationToken cancellationToken) =>
        await QuestionAsync(db, store, change, cancellationToken) is { } now ? now.Effect != agreed?.Effect
            // A mapping is only let go by a question that names it.
            : agreed is { LetGo.Count: > 0 };

    /// <summary>
    /// The question before HomePort stops following SHIP. Until then SHIP's groups decide and nobody is asked about these settings
    /// (<see cref="QuestionAsync(HomePortDb, SettingsStore, Func{OidcConfig, OidcConfig}, CancellationToken, bool)"/>); from then on they
    /// count. Inside the caller's transaction or snapshot; null when they give nobody admin rights.
    /// </summary>
    public static async Task<RightsQuestion?> AfterFollowingAsync(HomePortDb db, SettingsStore store, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        var nothing = FormSnapshot.Copy(config.Global);
        nothing.Enabled = false;
        return Ask(config with { Global = nothing }, config, await db.Groups.AsNoTracking().ToListAsync(cancellationToken));
    }

    /// <summary>
    /// Every mapped group of <paramref name="providerId"/> with the level it stands for, held ones too, whether or not accounts are
    /// made or updated now: that can be switched on later.
    /// </summary>
    public static IReadOnlyList<(string Group, int Level)> AllMappings(OidcConfig config, string providerId, IReadOnlyList<Group> groups) =>
        OidcPresets.Find(providerId) is { } preset ? [.. Rules.Of(preset, config.GetProvider(providerId), config.Global, groups, withHeld: true).Levels] : [];

    /// <summary>Those that stand for Admin or Co-Admin.</summary>
    public static IReadOnlyList<(string Group, int Level)> AdminMappings(OidcConfig config, string providerId, IReadOnlyList<Group> groups) =>
        [.. AllMappings(config, providerId, groups).Where(m => Privileged(m.Level))];

    private static (string?, string, string) Target(OidcPreset preset, OidcProviderSettings provider)
    {
        // Microsoft's tenant ID is the same however it's written, as sign-in compares it (OidcIdentity). Without an address of its own it's in the address too.
        var tenant = preset.IsEntra && Guid.TryParse(provider.TenantId, out var id) ? id.ToString() : provider.TenantId.Trim();
        var address = preset.DiscoveryUrlFor(new OidcProviderSettings { DiscoveryUrl = provider.DiscoveryUrl, TenantId = tenant, ClientId = provider.ClientId });
        return (Canonical(address), tenant, provider.ClientId.Trim());
    }

    /// <summary>The address, tenant and client <see cref="ForgetTrust(OidcPreset, OidcProviderSettings, OidcProviderSettings, DateTime, OidcProviderSettings?)"/> compares, to save.</summary>
    public static string TargetText(OidcPreset preset, OidcProviderSettings provider)
    {
        var (address, tenant, client) = Target(preset, provider);
        return string.Join(' ', new[] { address, tenant, client }.Where(part => !string.IsNullOrEmpty(part)));
    }

    /// <summary>The address and tenant alone: what a mapping waits at (<see cref="OidcProviderSettings.HeldFor"/>), whatever the client is.</summary>
    public static string AddressText(OidcPreset preset, OidcProviderSettings provider)
    {
        var (address, tenant, _) = Target(preset, provider);
        return string.Join(' ', new[] { address, tenant }.Where(part => !string.IsNullOrEmpty(part)));
    }

    /// <summary>Whether both lead to the same address, tenant and client.</summary>
    public static bool SameTarget(OidcPreset preset, OidcProviderSettings a, OidcProviderSettings b) => Target(preset, a) == Target(preset, b);

    // As it's requested (CredentialBindings compares it so too): the host without case or default port, the path and query as they are.
    private static string? Canonical(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) ? uri.AbsoluteUri : address;

    /// <summary>
    /// What an Admin trusted <paramref name="stored"/> with goes off when <paramref name="next"/> has another address, tenant or
    /// client: that was about the provider there. What the same save turns on anew stays on. Pinned keys stay too, they only refuse.
    /// Every such change, back to an earlier one too, is also noted with its time (<see cref="OidcConnection"/>), whatever the form says.
    /// </summary>
    /// <param name="loaded">
    /// What the form started from. Somebody else may have saved the new address since, which switched this off: a form from
    /// before that only still says on, nobody chose it for the new one.
    /// </param>
    /// <param name="now">From <see cref="ProviderConnection.ChangedAtAsync"/>.</param>
    /// <returns>What went off, in the page's words.</returns>
    public static IReadOnlyList<string> ForgetTrust(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings next, DateTime now, OidcProviderSettings? loaded = null)
    {
        next.ConnectionChanged = !stored.TargetLost && Target(preset, stored) == Target(preset, next) ? stored.ConnectionChanged
            // Never the same twice, so whoever compares two of them sees every change.
            : stored.ConnectionChanged is { } last && last >= now && !ClockAhead.IsAhead(last, now) ? last.AddTicks(1) : now;
        if (Target(preset, stored) != Target(preset, next))
        {
            // Connect SHIP's secret was for the client there.
            next.SecretConnected = null;
        }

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
            : ForgetTrust(preset, stored, FormSnapshot.Copy(form), default, loaded);

    // What ForgetTrust reads and writes, as SettingsStore names it.
    private static readonly string[] TrustProperties =
        ["discoveryUrl", "tenantId", "clientId", "trustProviderTwoFactor", "linkAdmins", "trustUsernames", "twoFactorAcr", OidcConnection.Property, "secretConnected"];

    /// <summary>
    /// <see cref="ForgetTrust(OidcPreset, OidcProviderSettings, OidcProviderSettings, DateTime, OidcProviderSettings?)"/> for whoever writes a settings
    /// section itself (the config API, the Organizr import): from <paramref name="saved"/> to <paramref name="next"/>, which is changed.
    /// Any other section than a provider's stays as it is.
    /// </summary>
    public static IReadOnlyList<string> ForgetTrust(string section, JsonObject saved, JsonObject next, DateTime now)
    {
        if (OidcPresets.All.FirstOrDefault(p => OidcProviderSettings.SectionFor(p.Id) == section) is not { } preset)
        {
            return [];
        }

        if (Read(saved) is not { } stored || Read(next) is not { } provider)
        {
            // Nobody can say whether it's still the same provider.
            next[OidcConnection.Property] = now;
            next.Remove("secretConnected");
            return [];
        }

        var off = ForgetTrust(preset, stored, provider, now);
        if (stored.ConnectionChanged != provider.ConnectionChanged)
        {
            next[OidcConnection.Property] = provider.ConnectionChanged;
        }

        if (provider.SecretConnected is null)
        {
            next.Remove("secretConnected");
        }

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
    public static string? ForgetForImport(string section, JsonObject saved, JsonObject merged, DateTime now) => ForgetTrust(section, saved, merged, now) is { Count: > 0 } off
        ? $"{section}: switched off {Listed(off)}, because you trusted that at another address, tenant or client than Organizr's. Turn it on again on the provider's page if you trust this one too."
        : null;

    /// <summary><paramref name="form"/> as a save over <paramref name="stored"/> leaves it after a yes, but for when.</summary>
    /// <param name="loaded">What the form started from, as the save takes it (<see cref="ForgetTrust(OidcPreset, OidcProviderSettings, OidcProviderSettings, DateTime, OidcProviderSettings?)"/>).</param>
    public static OidcProviderSettings AsSaved(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings form, OidcSettings shared, OidcProviderSettings? loaded = null)
    {
        var saved = FormSnapshot.Copy(form);
        // As the save does: User attributes is a page of its own.
        (saved.Attributes, saved.PinnedKeys) = (stored.Attributes, OidcKeyPins.Normalize(form.PinnedKeys));
        var hold = HoldAfter(preset, stored, form, shared, _ => true);
        saved.HeldGroups = stored.HeldGroups is null ? null : [.. hold.Groups];
        saved.HeldFor = hold.For;
        saved.SecretConnected = stored.SecretConnected;
        ForgetTrust(preset, stored, saved, default, loaded);
        return saved;
    }

    /// <summary>
    /// The groups <paramref name="stored"/> holds back that saving <paramref name="next"/> would let go: they were held for a SHIP
    /// that <paramref name="next"/> doesn't point at. Only once an Admin said yes to the question, and only those it named
    /// (<see cref="RightsQuestion.LetGo"/>). Another client at the same address is still that SHIP.
    /// </summary>
    public static IReadOnlyList<string> LetGo(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings next) =>
        stored is { HeldGroups: { Count: > 0 } held, HeldFor: { } from } && from != AddressText(preset, next) ? held : [];

    /// <summary>
    /// What's held back once <paramref name="form"/> is saved over <paramref name="stored"/>: the one place the pages, the API and
    /// the writes have it from, so the question is always about what the save does. At another address the hold is over for the
    /// mappings the Admin said yes to, and for names nobody maps any more: a question can't name those, and nothing lists them.
    /// </summary>
    /// <param name="named">Whether the question named this mapping; before the question, whether it will.</param>
    public static HoldChange HoldAfter(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings form, OidcSettings shared, Func<string, bool> named)
    {
        var (held, over) = (stored.HeldGroups ?? [], LetGo(preset, stored, form));
        var mapped = form.MappingTable(shared);
        var letGo = over.Where(g => mapped.ContainsKey(g.Trim()) && named(g)).ToList();
        var left = over.Count == 0 ? held : [.. held.Where(g => mapped.ContainsKey(g.Trim()) && !named(g))];
        var too = HeldToo(stored, left, shared, form, shared);
        return new([.. left.Concat(too).Distinct(StringComparer.OrdinalIgnoreCase)], left.Count == 0 ? null : stored.HeldFor, letGo, too);
    }

    /// <summary>
    /// The mappings in <paramref name="next"/> that wait as well, because they're new or give another group than before and find
    /// people that one which waits would find ("/Crew" besides "Crew"): another spelling isn't a way around the wait.
    /// </summary>
    private static IReadOnlyList<string> HeldToo(OidcProviderSettings stored, IReadOnlyCollection<string>? held, OidcSettings sharedBefore, OidcProviderSettings next, OidcSettings sharedAfter)
    {
        if (held is not { Count: > 0 })
        {
            return [];
        }

        var before = stored.MappingTable(sharedBefore);
        return [.. next.MappingTable(sharedAfter)
            .Where(row => !(before.TryGetValue(row.Key, out var group) && group == row.Value) && !held.Contains(row.Key, StringComparer.OrdinalIgnoreCase) && held.Any(name => GroupMapper.CanMatchTheSame(name, row.Key)))
            .Select(row => row.Key)];
    }

    /// <summary><paramref name="config"/> as saving the shared settings leaves it: their mappings may wait for a provider too (<see cref="HeldToo"/>).</summary>
    public static OidcConfig WithShared(OidcConfig config, OidcSettings shared) => Holding(config, config with { Global = shared });

    /// <summary><paramref name="after"/> with every mapping held that has to wait too, coming from <paramref name="before"/> (<see cref="HeldToo"/>).</summary>
    public static OidcConfig Holding(OidcConfig before, OidcConfig after)
    {
        foreach (var (id, stored) in before.Providers)
        {
            if (HeldToo(stored, stored.HeldGroups, before.Global, after.GetProvider(id), after.Global) is { Count: > 0 } more)
            {
                var provider = FormSnapshot.Copy(after.GetProvider(id));
                provider.HeldGroups = [.. stored.HeldGroups!, .. more];
                after = after.With(id, provider);
            }
        }

        return after;
    }

    /// <summary>The names from <see cref="ForgetTrust"/> as a list in a sentence.</summary>
    public static string Listed(IReadOnlyList<string> off) => Join([.. off], "and");

    /// <summary>Everything about a provider that decides who somebody is, which groups they're in and what that gives them.</summary>
    /// <param name="Reads">Where the answers come from and how they're read: who is found, and what their groups are.</param>
    /// <param name="Pins">The signing keys it's held to; empty takes any.</param>
    /// <param name="Table">The mappings as sign-in looks them up.</param>
    /// <param name="Missing">The mapped groups that aren't there any more: their people get <paramref name="Default"/>.</param>
    /// <param name="Default">The level of a new account that no mapping matches.</param>
    /// <param name="LinksAdmins">It links Admin and Co-Admin accounts by itself (<see cref="OidcProviderSettings.LinkAdmins"/>), and there's something to find them by.</param>
    /// <param name="Waiting">The mappings that wait for an Admin: a group one of them finds gives nothing by another one either (<see cref="MappedMatch"/>).</param>
    /// <param name="Attributes">What fills an account's names and addresses, which others may be found by.</param>
    private sealed record Rules(
        Reads Reads, HashSet<string> Pins, Dictionary<string, int> Table, HashSet<int> Missing, string Mode, bool Updates, bool Creates, int Default, bool LinksAdmins, HashSet<(string Group, int Id)> Waiting, string Attributes)
    {
        /// <param name="withHeld">
        /// Every mapping there is: also those that wait for an Admin (<see cref="OidcProviderSettings.HeldGroups"/>), and whether or
        /// not SHIP is asked for its groups, since sign-in goes by what SHIP sends.
        /// </param>
        public static Rules Of(OidcPreset preset, OidcProviderSettings provider, OidcSettings shared, IReadOnlyList<Group> groups, bool withHeld = false)
        {
            // The providers with a login claim of their own are always trusted with user names.
            var (trustsNames, claim, scopes) = (preset.LoginClaim is not null || provider.TrustUsernames, preset.GroupClaimFor(provider, shared), preset.ScopesFor(provider));
            // The provider's own mappings, else the shared ones. SHIP only sends its groups when they're asked for; another claim has nothing to do with that.
            var table = !withHeld && preset.Id == OidcPresets.Ship && claim == "groups" && !scopes.Contains("groups") ? []
                : provider.MappingTable(shared).Where(row => withHeld || !provider.Holds(row.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
            return new(
                new(preset.Id, Target(preset, provider), claim, string.Join(' ', scopes.Order(StringComparer.Ordinal)), provider.IdTokenOnly, trustsNames, shared.LinkExistingUsers),
                [.. provider.PinnedKeys], table, [.. table.Values.Where(id => groups.All(g => g.Id != id))],
                shared.GroupMappingMode, provider.ShouldUpdateGroups(shared), shared.AutoCreateUsers, GroupMappingRows.GroupSignInGives(null, shared.DefaultGroupId, groups),
                provider.LinkAdmins && (trustsNames || shared.LinkExistingUsers),
                [.. provider.MappingTable(shared).Where(row => provider.Holds(row.Key)).Select(row => (row.Key.ToUpperInvariant(), row.Value))], JsonSerializer.Serialize(provider.Attributes));
        }

        /// <summary>All of it in one text, to compare (records compare their lists by reference), with the mappings that <paramref name="held"/> says wait.</summary>
        public string Describe(Func<string, bool> held) => JsonSerializer.Serialize(new
        {
            Reads.Provider,
            Target = new[] { Reads.Target.Item1, Reads.Target.Item2, Reads.Target.Item3 },
            Reads.Claim,
            Reads.Scopes,
            Reads.IdTokenOnly,
            Reads.TrustsNames,
            Reads.FindsByEmail,
            Pins = Pins.Order(StringComparer.Ordinal),
            Mappings = Levels.OrderBy(m => m.Group, StringComparer.Ordinal).Select(m => new { m.Group, m.Level, Id = Table[m.Group], Held = held(m.Group) }),
            Mode,
            Updates,
            Creates,
            Default,
            LinksAdmins,
            Attributes,
        });

        /// <summary>The mapped groups whose people get admin rights, and the level.</summary>
        public IEnumerable<(string Group, int Level)> Mapped => !Updates && !Creates ? [] : Levels.Where(row => Privileged(row.Level));

        /// <summary>Every mapped group and its level.</summary>
        public IEnumerable<(string Group, int Level)> Levels => Table.Select(row => (row.Key, Level: Missing.Contains(row.Value) ? Default : row.Value));

        /// <summary>Whether anybody can get admin rights with these at all.</summary>
        public bool GivesRights => LinksAdmins || (Creates && Privileged(Default)) || Mapped.Any();
    }

    private sealed record Reads(string Provider, (string?, string, string) Target, string Claim, string Scopes, bool IdTokenOnly, bool TrustsNames, bool FindsByEmail);

    private static bool Privileged(int level) => GroupLevels.Allows(level, GroupLevels.CoAdmin);

    /// <summary>
    /// Whether going from <paramref name="old"/> to <paramref name="next"/> can't give anybody more rights, whoever they are and
    /// whatever the provider says about them. A short list on purpose, and anything that isn't on it asks: each line holds
    /// whatever the other settings are, so they hold together as well. Asking once too often is fine.
    /// </summary>
    private static bool RaisesNobody(Rules old, Rules next)
    {
        // Another address, claim, scope or way to find accounts can mean other people or other groups.
        if (old.Reads != next.Reads || old.Mode != next.Mode)
        {
            return false;
        }

        // One that waited and is gone, counts or gives another group: what it held back counts by the other mappings from now on.
        if (!old.Waiting.IsSubsetOf(next.Waiting))
        {
            return false;
        }

        // Fewer keys only refuse. The first ones also change which of the provider's answers counts.
        if (!next.Pins.SetEquals(old.Pins) && (next.Pins.Count == 0 || !next.Pins.IsSubsetOf(old.Pins)))
        {
            return false;
        }

        var sameTable = old.Table.Count == next.Table.Count && old.Table.All(row => next.Table.TryGetValue(row.Key, out var id) && id == row.Value);
        // An Admin's account that gets linked by itself keeps its rights unless a mapping takes them, so what takes them counts too.
        if (next.LinksAdmins)
        {
            return old.LinksAdmins && sameTable && old.Updates == next.Updates && old.Creates == next.Creates && old.Default == next.Default && old.Attributes == next.Attributes;
        }

        // Without these, people keep the group they have, or don't get in.
        if ((next.Updates && !old.Updates) || (next.Creates && !old.Creates))
        {
            return false;
        }

        return NotMore(old.Default, next.Default) && (sameTable || OnlyLess());

        static bool NotMore(int was, int now) => !Privileged(now) || now >= was;

        // The number of a group that's gone still counts when one of several is picked, and then gives the default one.
        bool OnlyLess() => old.Missing.Count == 0 && next.Missing.Count == 0 &&
            // A new name for an ordinary group only takes people from other mappings, and an old one may give less.
            next.Table.All(row => old.Table.TryGetValue(row.Key, out var was) ? NotMore(was, row.Value) : !Privileged(row.Value)) &&
            // Without its mapping, somebody counts by their other groups, or by a shorter form of the same name. That can only be
            // less than Admin was; for any other group it can be more.
            old.Table.All(row => next.Table.ContainsKey(row.Key) || row.Value == GroupLevels.Admin);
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

    private static string? Names(IEnumerable<string> groups)
    {
        var names = groups.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(name => $"\"{name}\"").ToList();
        return names.Count == 0 ? null : Join(names, "or");
    }

    private static string Join(List<string> items, string last) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} {last} {items[^1]}";
}

/// <summary>What a save leaves held back (<see cref="OidcAdminRights.HoldAfter"/>).</summary>
/// <param name="Groups">All of it.</param>
/// <param name="For">The address it's held for.</param>
/// <param name="LetGo">The mappings that count from now on.</param>
/// <param name="Too">Those that wait from now on, as another way to write one that does.</param>
internal sealed record HoldChange(IReadOnlyList<string> Groups, string? For, IReadOnlyList<string> LetGo, IReadOnlyList<string> Too);
