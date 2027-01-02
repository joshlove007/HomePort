using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What somebody's groups give them at single sign-on.</summary>
/// <param name="Group">The group their mappings give, without the ones that wait for an Admin (<see cref="OidcProviderSettings.HeldGroups"/>); null when none counts.</param>
/// <param name="WithHeld">What it would be with the waiting ones, set only when one of their groups has such a mapping.</param>
internal readonly record struct MappedLevel(int? Group, int? WithHeld = null)
{
    /// <summary>The mappings it came from, so what waits by the time it's saved can be looked at again (<see cref="Holding"/>).</summary>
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
        Of(matches.Select(m => (m.Group, m.Held)), mode) with { Matches = matches, Mode = mode };

    /// <summary>
    /// The same with the mappings that wait now: a sign-in can take minutes (the two-factor code), and one held meanwhile doesn't
    /// count for it. One that waited when it began goes on waiting for it.
    /// </summary>
    /// <param name="now">The mappings there are by now: one that came meanwhile and waits finds people too.</param>
    public MappedLevel Holding(Func<string, bool> holds, Dictionary<string, int> now) =>
        Matches is null || Mode is null ? this
            : Of([.. Matches.Select(m => m with { Held = m.Held || m.Keys.Concat(GroupMapper.Keys(now, m.Sent)).Any(holds) })], Mode);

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

/// <summary>One of somebody's groups that a mapping finds.</summary>
/// <param name="Sent">The group as the provider sent it. Only kept in memory until the sign-in is done, never logged or sent to the browser.</param>
/// <param name="Keys">Every mapping that finds it, the one that counts first (<see cref="GroupMapper.Keys"/>).</param>
/// <param name="Group">What that one gives.</param>
/// <param name="Held">One of them waited for an Admin.</param>
internal sealed record MappedMatch(string Sent, IReadOnlyList<string> Keys, int Group, bool Held)
{
    // The generated one would print the group's name.
    public override string ToString() => nameof(MappedMatch);
}
