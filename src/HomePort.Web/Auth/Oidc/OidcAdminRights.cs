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
        return await SettingsSnapshot.ReadAsync(db, async () =>
        {
            // While HomePort follows SHIP, SHIP's groups decide and none of this counts.
            if (await ShipMode.IsOnAsync(db, cancellationToken))
            {
                return null;
            }

            var before = await OidcConfig.LoadAsync(store, cancellationToken);
            return Question(before, change(before), await db.Groups.AsNoTracking().ToListAsync(cancellationToken));
        }, cancellationToken);
    }

    /// <summary>Who gets admin rights under <paramref name="after"/> but not under <paramref name="before"/>, over every provider that's on; null when nobody does.</summary>
    public static string? Question(OidcConfig before, OidcConfig after, IReadOnlyList<Group> groups)
    {
        var had = Grants(before, groups);
        var gained = Grants(after, groups).Select(grant => grant.Without(had)).Where(grant => grant.Existing || grant.New).ToList();
        if (gained.Count == 0)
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

        var others = gained.Any(g => g.Existing) ? string.Empty : " People who already have an account keep their group.";
        return $"With these settings, {Join(parts, "and")}.{others} Admins control all of HomePort and Co-Admins most of it: only confirm if you trust them with that.";
    }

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
        next.ConnectionChanged = Target(preset, stored) == Target(preset, next) ? stored.ConnectionChanged
            // Never the same twice, so whoever compares two of them sees every change.
            : stored.ConnectionChanged is { } last && last >= now && !ClockAhead.IsAhead(last, now) ? last.AddTicks(1) : now;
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
        ["discoveryUrl", "tenantId", "clientId", "trustProviderTwoFactor", "linkAdmins", "trustUsernames", "twoFactorAcr", OidcConnection.Property];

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
            return [];
        }

        var off = ForgetTrust(preset, stored, provider, now);
        if (stored.ConnectionChanged != provider.ConnectionChanged)
        {
            next[OidcConnection.Property] = provider.ConnectionChanged;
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

    /// <summary><paramref name="form"/> as a save over <paramref name="stored"/> leaves it, but for when.</summary>
    public static OidcProviderSettings AsSaved(OidcPreset preset, OidcProviderSettings stored, OidcProviderSettings form)
    {
        var saved = FormSnapshot.Copy(form);
        ForgetTrust(preset, stored, saved, default);
        return saved;
    }

    /// <summary>The names from <see cref="ForgetTrust"/> as a list in a sentence.</summary>
    public static string Listed(IReadOnlyList<string> off) => Join([.. off], "and");

    /// <summary>One way to admin rights: a provider's group, or no group for whoever no mapping matches.</summary>
    /// <param name="Source">The provider, where it's found and the claim: the same group name elsewhere is other people.</param>
    /// <param name="Mode">Which mapping wins for somebody in several groups; null when there's only one.</param>
    /// <param name="Existing">Accounts that are there already get them too.</param>
    /// <param name="New">New accounts get them.</param>
    private sealed record Grant(string Source, string? Mode, string? Group, int Level, bool Existing, bool New)
    {
        /// <summary>What's left of this when <paramref name="had"/> was already so.</summary>
        public Grant Without(List<Grant> had)
        {
            var same = had.Where(g => g.Source == Source && string.Equals(g.Group, Group, StringComparison.OrdinalIgnoreCase) && g.Level <= Level &&
                (g.Mode is null || Mode is null || g.Mode == Mode || Mode == OidcSettings.ModeLowest)).ToList();
            return this with { Existing = Existing && !same.Exists(g => g.Existing), New = New && !same.Exists(g => g.New) };
        }
    }

    private static List<Grant> Grants(OidcConfig config, IReadOnlyList<Group> groups)
    {
        var grants = new List<Grant>();
        foreach (var (preset, provider) in config.UsableProviders())
        {
            var shared = config.Global;
            var place = $"{preset.Id}\n{provider.DiscoveryUrl.Trim()}\n{provider.TenantId.Trim()}";
            // As sign-in takes them: the provider's own, else the shared ones, and the first of two spellings.
            var mappings = (provider.GroupMappings is { Count: > 0 } own ? own : shared.GroupMappings ?? [])
                .GroupBy(m => m.Key.Trim(), StringComparer.OrdinalIgnoreCase).Select(same => (Group: same.Key, Id: same.First().Value)).ToList();
            // SHIP only sends groups when they're asked for.
            if (preset.Id == OidcPresets.Ship && !preset.ScopesFor(provider).Contains("groups"))
            {
                mappings = [];
            }

            foreach (var (group, id) in mappings)
            {
                Add(new($"{place}\n{preset.GroupClaimFor(provider, shared)}", mappings.Count > 1 ? shared.GroupMappingMode : null, group,
                    GroupMappingRows.GroupSignInGives(id, shared.DefaultGroupId, groups), provider.ShouldUpdateGroups(shared), shared.AutoCreateUsers));
            }

            Add(new(place, null, null, GroupMappingRows.GroupSignInGives(null, shared.DefaultGroupId, groups), Existing: false, shared.AutoCreateUsers));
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

    private static string? Names(IEnumerable<Grant> grants)
    {
        var names = grants.Select(g => g.Group!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(name => $"\"{name}\"").ToList();
        return names.Count == 0 ? null : Join(names, "or");
    }

    private static string Join(List<string> items, string last) =>
        items.Count == 1 ? items[0] : $"{string.Join(", ", items.Take(items.Count - 1))} {last} {items[^1]}";
}
