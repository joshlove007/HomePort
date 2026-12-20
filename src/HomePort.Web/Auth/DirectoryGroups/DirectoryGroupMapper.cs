namespace HomePort.Web.Auth.DirectoryGroups;

internal enum DirectoryGroupOutcome
{
    /// <summary>A mapping matched: <see cref="DirectoryGroupDecision.GroupId"/> is its HomePort group.</summary>
    Mapped,

    /// <summary>No mapping matched; the default group applies.</summary>
    Default,

    /// <summary>No mapping matched and there's no default group: the account keeps its group.</summary>
    Keep,

    /// <summary>No mapping matched and sign-in is refused.</summary>
    Deny,

    /// <summary>The person's groups couldn't be read (or not all of them): nothing changes.</summary>
    Unreadable,
}

/// <summary>A mapping that matched: the key as the admin wrote it, its HomePort group and the directory group it matched.</summary>
internal sealed record DirectoryGroupMatch(string Key, int GroupId, LdapGroup Group);

/// <summary>What the mapping says for one person, and every mapping that matched (in the admin's order), for the preview.</summary>
internal sealed record DirectoryGroupDecision(DirectoryGroupOutcome Outcome, int? GroupId, DirectoryGroupMatch? Winner, IReadOnlyList<DirectoryGroupMatch> Matches);

/// <summary>Turns a person's directory groups into a HomePort group (<see cref="DirectoryGroupSettings"/>). No I/O.</summary>
internal static class DirectoryGroupMapper
{
    /// <summary>
    /// Every mapping is checked in order against every group. A key with <c>=</c> is a DN and matches a group's DN (case
    /// and spaces around separators don't count); any other key matches a group's common name (the DN's first value) or
    /// one of its names (<c>cn</c>, <c>sAMAccountName</c>), without case, after a <c>DOMAIN\</c> prefix. The most
    /// privileged HomePort group (smallest id) among the matches wins, the earlier mapping on a tie. Groups that couldn't
    /// all be read never decide anything: an incomplete list could demote someone.
    /// </summary>
    public static DirectoryGroupDecision Decide(DirectoryGroupSettings settings, LdapGroups? groups)
    {
        if (groups is null || groups.Truncated)
        {
            return new DirectoryGroupDecision(DirectoryGroupOutcome.Unreadable, null, null, []);
        }

        var matches = new List<DirectoryGroupMatch>();
        foreach (var (key, groupId) in settings.Mappings)
        {
            if (groups.Items.FirstOrDefault(group => Matches(key, group)) is { } group)
            {
                matches.Add(new DirectoryGroupMatch(key, groupId, group));
            }
        }

        if (matches.Count > 0)
        {
            var winner = matches.MinBy(m => m.GroupId)!;
            return new DirectoryGroupDecision(DirectoryGroupOutcome.Mapped, winner.GroupId, winner, matches);
        }

        return settings.DenyWhenNoMatch ? new DirectoryGroupDecision(DirectoryGroupOutcome.Deny, null, null, [])
            : settings.DefaultGroupId is { } fallback ? new DirectoryGroupDecision(DirectoryGroupOutcome.Default, fallback, null, [])
            : new DirectoryGroupDecision(DirectoryGroupOutcome.Keep, null, null, []);
    }

    /// <summary>Whether the mapping key <paramref name="key"/> names <paramref name="group"/> (see <see cref="Decide"/>).</summary>
    public static bool Matches(string key, LdapGroup group)
    {
        var wanted = key.Trim();
        if (wanted.Length == 0)
        {
            return false;
        }

        if (LdapNames.IsDn(wanted))
        {
            return string.Equals(LdapNames.NormalizeDn(wanted), LdapNames.NormalizeDn(group.Dn), StringComparison.Ordinal);
        }

        var name = wanted[(wanted.LastIndexOf('\\') + 1)..].Trim();
        return name.Length > 0 &&
               (string.Equals(LdapNames.FirstValue(group.Dn), name, StringComparison.OrdinalIgnoreCase) ||
                group.Names.Any(n => string.Equals(n.Trim(), name, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>A group as people know it: its common name, else its DN.</summary>
    public static string NameOf(LdapGroup group) =>
        group.Names.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? LdapNames.FirstValue(group.Dn) ?? group.Dn;
}
