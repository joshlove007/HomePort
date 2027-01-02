using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What somebody's groups give them at single sign-on.</summary>
/// <param name="Group">The group their mappings give, without the ones that wait for an Admin (<see cref="OidcProviderSettings.HeldGroups"/>); null when none counts.</param>
/// <param name="WithHeld">What it would be with the waiting ones, set only when one of their groups has such a mapping.</param>
internal readonly record struct MappedLevel(int? Group, int? WithHeld = null)
{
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
