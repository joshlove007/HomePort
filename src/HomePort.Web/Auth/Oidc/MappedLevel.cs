using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What somebody's groups give them at single sign-on.</summary>
/// <param name="Group">The group their mappings give, without the ones that wait for an Admin (<see cref="OidcProviderSettings.HeldGroups"/>); null when none counts.</param>
/// <param name="WithHeld">What it would be with the waiting ones, set only when one of their groups has such a mapping.</param>
internal readonly record struct MappedLevel(int? Group, int? WithHeld = null)
{
    /// <summary>Everything the provider sent, with the mappings it came from, so what waits by the time it's saved can be looked at again (<see cref="Holding"/>).</summary>
    public IReadOnlyList<MappedMatch>? Matches { get; init; }

    /// <summary>Which of <see cref="Matches"/> counts (<see cref="OidcSettings.GroupMappingMode"/>).</summary>
    public string? Mode { get; init; }

    public static implicit operator MappedLevel(int? group) => new(group);

    public static MappedLevel Of(IEnumerable<(int Group, bool Held)> matches, string mode)
    {
        var all = matches.ToList();
        var group = GroupMapper.Pick(all.Where(m => !m.Held).Select(m => (int?)m.Group), mode);
        if (!all.Exists(m => m.Held) || GroupMapper.Pick(all.Select(m => (int?)m.Group), mode) is not { } full)
        {
            return new(group);
        }

        // Leaving one out never gives more than it would have given (the first match may be the lower one).
        return new(group is { } other ? Math.Max(other, full) : null, full);
    }

    public static MappedLevel Of(IReadOnlyList<MappedMatch> matches, string mode) =>
        Of(matches.Where(m => m.Group is not null).Select(m => (m.Group!.Value, m.Held)), mode) with { Matches = matches, Mode = mode };

    /// <summary>
    /// Somebody's groups, each with the mappings in <paramref name="table"/> that find it. A group is looked up among all mappings first: a
    /// held one never falls through to a shorter form of its name, and one that a held mapping finds too waits with it, whichever counts
    /// first. Those that no mapping finds are kept too, for as long as the sign-in waits: one may be held back by the time it's saved.
    /// The preview on the admin pages asks here as well.
    /// </summary>
    public static MappedLevel Of(IEnumerable<string> groups, Dictionary<string, int> table, Func<string, bool> holds, string mode) =>
        Of([.. groups.Select(group => (Sent: group, Keys: GroupMapper.Keys(table, group)))
            .Select(g => new MappedMatch(g.Sent, g.Keys, g.Keys.Count > 0 ? table[g.Keys[0]] : null, g.Keys.Exists(holds.Invoke)))], mode);

    /// <summary>
    /// The same with the mappings that wait now: a sign-in can take minutes (the two-factor code), and one held meanwhile doesn't
    /// count for it. One that waited when it began goes on waiting for it.
    /// </summary>
    /// <param name="now">The mappings there are by now: one that came meanwhile and waits finds people too.</param>
    public MappedLevel Holding(Func<string, bool> holds, Dictionary<string, int> now)
    {
        return Matches is null || Mode is null ? this
            : Of([.. Matches.Select(m => Now(m, GroupMapper.Keys(now, m.Sent)))], Mode);

        // One that nothing found when the sign-in began still gives nothing, but a mapping that waits for it by now keeps the level.
        MappedMatch Now(MappedMatch match, IReadOnlyList<string> keys) =>
            match.Held || match.Keys.Concat(keys).Any(holds) ? match with { Held = true, Group = match.Group ?? now[keys[0]] } : match;
    }

    /// <summary>
    /// The group for an account that's in <paramref name="current"/> now, or null to leave it there. A waiting mapping changes
    /// nobody, up or down: who is an Admin or Co-Admin stays what they are, and nobody else gets less because another mapping
    /// decides for now.
    /// </summary>
    public int? For(int current)
    {
        if (WithHeld is null)
        {
            return Group;
        }

        return !GroupLevels.Allows(current, GroupLevels.CoAdmin) && Group < current ? Group : null;
    }
}

/// <summary>One of somebody's groups, whether or not a mapping finds it.</summary>
/// <param name="Sent">The group as the provider sent it. Only kept in memory until the sign-in is done, never logged or sent to the browser.</param>
/// <param name="Keys">Every mapping that finds it, the one that counts first (<see cref="GroupMapper.Keys"/>).</param>
/// <param name="Group">What that one gives; null when none finds it.</param>
/// <param name="Held">One of them waited for an Admin.</param>
internal sealed record MappedMatch(string Sent, IReadOnlyList<string> Keys, int? Group, bool Held)
{
    // The generated one would print the group's name.
    public override string ToString() => nameof(MappedMatch);
}
