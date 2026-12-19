using HomePort.Data;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// Words for group levels, so admin pages never show Organizr's numbers ("Up to Group 998"). Pass the groups as the
/// page read them (any order). See docs/development.md "Group labels".
/// </summary>
public static class GroupLabels
{
    public const string Everyone = "Everyone";

    public const string AnySignedIn = "Anyone signed in";

    public const string Nobody = "Nobody";

    public const string RemovedGroup = "Removed group";

    // Only role words are made plural; anything else ("Family", "Staff") reads fine as typed and is left alone.
    private static readonly Dictionary<string, string> Plurals = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Admin"] = "Admins",
        ["Co-Admin"] = "Co-Admins",
        ["Administrator"] = "Administrators",
        ["User"] = "Users",
        ["Guest"] = "Guests",
        ["Member"] = "Members",
        ["Moderator"] = "Moderators",
        ["Owner"] = "Owners",
        ["Editor"] = "Editors",
        ["Viewer"] = "Viewers",
        ["Friend"] = "Friends",
        ["Parent"] = "Parents",
        ["Adult"] = "Adults",
        ["Kid"] = "Kids",
        ["Child"] = "Children",
        ["Manager"] = "Managers",
    };

    /// <summary>The group someone is in, as its name: "User", "Guest". "Anyone signed in" for 998, "Removed group" for an unknown id.</summary>
    public static string Name(int groupId, IReadOnlyList<Group> groups) =>
        groups.FirstOrDefault(g => g.Id == groupId)?.Name
        ?? (groupId == GroupLevels.AnySignedIn ? AnySignedIn : RemovedGroup);

    /// <summary>The people in one group: "Users", "Guests", "Family". "Anyone signed in" for 998, "Removed group" for an unknown id.</summary>
    public static string Describe(int groupId, IReadOnlyList<Group> groups) =>
        groups.FirstOrDefault(g => g.Id == groupId) is { } group
            ? Plural(group.Name)
            : groupId == GroupLevels.AnySignedIn ? AnySignedIn : RemovedGroup;

    /// <summary>
    /// Who passes a "level N" check (caller's group id &lt;= <paramref name="level"/>): "Admins only", "Users and above",
    /// "Anyone signed in" (998), "Everyone" (999). For homepage widgets, OIDC defaults and other single thresholds.
    /// </summary>
    public static string AndAbove(int level, IReadOnlyList<Group> groups) => DescribeRange(level, GroupLevels.Admin, groups);

    /// <summary>
    /// Who sees a tab: everyone whose group id is between <paramref name="groupIdMax"/> (the most privileged group that
    /// sees it) and <paramref name="groupId"/> (the least privileged one), the tab's two columns. "Users and above",
    /// "Admins only", "Everyone", "Power Users to Users", "Super Users and below, guests too".
    /// </summary>
    public static string DescribeRange(int groupId, int groupIdMax, IReadOnlyList<Group> groups)
    {
        var ordered = groups.OrderBy(g => g.Id).ToList();
        if (ordered.Count == 0 || groupIdMax <= ordered[0].Id)
        {
            if (groupId >= GroupLevels.Guest)
            {
                return Everyone;
            }

            if (groupId == GroupLevels.AnySignedIn)
            {
                return AnySignedIn;
            }

            // The least privileged group that still passes; a removed group's level counts as the next one up.
            var last = ordered.LastOrDefault(g => g.Id <= groupId);
            return last is null ? Nobody
                : last == ordered[0] ? $"{Plural(last.Name)} only"
                : $"{Plural(last.Name)} and above";
        }

        var members = ordered.Where(g => groupIdMax <= g.Id && g.Id <= groupId).ToList();
        return members switch
        {
            [] => Nobody,
            [var only] => $"{Plural(only.Name)} only",
            _ when groupId >= GroupLevels.Guest => $"{Plural(members[0].Name)} and below, guests too",
            _ => $"{Plural(members[0].Name)} to {Plural(members[^1].Name)}",
        };
    }

    /// <summary>
    /// Who sees a tab: <see cref="DescribeRange"/>, plus the admins and co-admins a tab marked "always show to admins"
    /// (<paramref name="addToAdmin"/>) reaches outside its range: "Guests only, plus Admins and Co-Admins".
    /// </summary>
    public static string DescribeTab(int groupId, int groupIdMax, bool addToAdmin, IReadOnlyList<Group> groups)
    {
        var range = DescribeRange(groupId, groupIdMax, groups);
        if (!addToAdmin)
        {
            return range;
        }

        var extra = groups
            .Where(g => g.Id <= GroupLevels.CoAdmin && !(groupIdMax <= g.Id && g.Id <= groupId))
            .OrderBy(g => g.Id)
            .Select(g => Plural(g.Name))
            .ToList();
        if (extra.Count == 0)
        {
            return range;
        }

        var who = string.Join(" and ", extra);
        return range == Nobody ? who : $"{range}, plus {who}";
    }

    /// <summary>
    /// The "who can see it" choices for a single threshold, most privileged first: each group but Guest "and above",
    /// then "Anyone signed in" (998) and "Everyone" (999).
    /// </summary>
    public static IReadOnlyList<(int Id, string Label)> Choices(IReadOnlyList<Group> groups) =>
    [
        .. groups.Where(g => g.Id < GroupLevels.AnySignedIn).OrderBy(g => g.Id).Select(g => (g.Id, AndAbove(g.Id, groups))),
        (GroupLevels.AnySignedIn, AnySignedIn),
        (GroupLevels.Guest, Everyone),
    ];

    /// <summary>"Users" for "User": only the last word, and only when it's a role word HomePort knows.</summary>
    public static string Plural(string name)
    {
        var start = name.LastIndexOf(' ') + 1;
        var word = name[start..];
        if (!Plurals.TryGetValue(word, out var plural))
        {
            return name;
        }

        if (char.IsLower(word[0]))
        {
            plural = char.ToLowerInvariant(plural[0]) + plural[1..];
        }

        return name[..start] + plural;
    }
}
