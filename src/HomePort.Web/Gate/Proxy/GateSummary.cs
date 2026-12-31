using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Web.Admin.Overview;

namespace HomePort.Web.Gate.Proxy;

internal enum GateVerdict
{
    Anyone,
    SignIn,
    Refused,
}

/// <summary>What one kind of client (on the LAN or off it) gets on one part of an app, from <see cref="GateAccess"/>.</summary>
internal readonly record struct GateWho(GateVerdict Verdict, int MinGroupId, bool UseAllowLists)
{
    /// <summary>The gate's own answer (<see cref="GateMiddleware.DecideAsync"/>): refused, signed in and allowed, or anyone.</summary>
    public static GateWho For(GateAccess access, bool lan) =>
        access.Refuses(lan) ? new(GateVerdict.Refused, access.MinGroupId, false)
        : access.NeedsSignIn(lan) ? new(GateVerdict.SignIn, access.MinGroupId, access.UseAllowLists)
        : new(GateVerdict.Anyone, access.MinGroupId, false);
}

/// <summary>Paths that get the same answer; no paths is the rest of the app.</summary>
internal sealed record GateSummaryPart(IReadOnlyList<string> Paths, GateWho Lan, GateWho Elsewhere);

internal sealed record GateSummaryLine(string Label, string Text);

/// <summary>The names the summary uses for group levels and user ids.</summary>
internal sealed record GateNames(IReadOnlyList<(int Id, string Name)> Groups, IReadOnlyDictionary<int, string> Users)
{
    /// <summary>
    /// People who can't sign in now. Set, the summary leaves them out of who gets in; <see cref="GateSummary.BlockedText"/>
    /// names them. The editor and the import describe the settings themselves and don't set it.
    /// </summary>
    public IReadOnlySet<int> Blocked { get; init; } = new HashSet<int>();
}

/// <summary>
/// Who gets into a gated app, in words, for Admin > Gate: "On your LAN (192.168.0.0/24): anyone, no sign-in · Elsewhere:
/// Admin → User, plus bob, signed in · /admin: Admins only, signed in, even on your LAN". Every part is worked out by
/// asking the gate's own rules (<see cref="GatePathRules.Access"/> on the route <see cref="GateConfig.ToRoute"/> builds)
/// what a request for that path needs, on the LAN and off it, so the words can't drift from what the gate does.
/// </summary>
internal sealed record GateSummary(IReadOnlyList<GateSummaryPart> Parts, IReadOnlyList<GateSummaryLine> Lines)
{
    private const string Placeholder = "http://summary.invalid/";
    private const int NamedUsers = 3;
    private const int NamedNetworks = 2;

    /// <summary>All the lines in one sentence, for a tooltip.</summary>
    public string Text => string.Join(" · ", Lines.Select(line => $"{line.Label}: {line.Text}"));

    /// <summary>
    /// The summary of a stored app (or a <see cref="Draft"/>), with <paramref name="globalLan"/> standing in for an
    /// app without LAN networks of its own, as in the gate. <paramref name="unfinishedRules"/> are path rules the form
    /// holds that the summary leaves out until they can be saved.
    /// </summary>
    public static GateSummary For(GatedApp app, IReadOnlyList<IPNetwork> globalLan, GateNames names, int unfinishedRules = 0)
    {
        var route = GateConfig.ToRoute(Uri.TryCreate(app.BackendUrl, UriKind.Absolute, out _) ? app : Copy(app), globalLan, null, [], 0)!;
        var hasLan = route.LanNetworks.Count > 0;
        GateSummaryPart Part(IReadOnlyList<string> paths, string path)
        {
            var access = GatePathRules.Access(route, new PathString(path));
            return new GateSummaryPart(paths, GateWho.For(access, hasLan), GateWho.For(access, lan: false));
        }

        var rest = Part([], "/");
        IEnumerable<string> prefixes = app.Mode == GateMode.Paths ? route.PathPrefixes : [];
        // Case-sensitive: the gate matches rules exactly, so /Admin and /admin can get different answers.
        var paths = prefixes
            .Concat(app.PathRules.Select(rule => rule.Prefix).Where(prefix => GatePathRules.PrefixError(prefix) is null))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var parts = new List<GateSummaryPart> { rest };
        foreach (var part in paths.Select(path => Part([path], path)))
        {
            // Paths that get the same answer share a line.
            var index = parts.FindIndex(1, other => other.Lan == part.Lan && other.Elsewhere == part.Elsewhere);
            if (index < 0)
            {
                parts.Add(part);
            }
            else
            {
                parts[index] = parts[index] with { Paths = [.. parts[index].Paths, .. part.Paths] };
            }
        }

        var lines = new List<GateSummaryLine>();
        if (app.Mode == GateMode.Open && rest.Lan == rest.Elsewhere && rest.Elsewhere.Verdict == GateVerdict.Anyone)
        {
            lines.Add(new("Everywhere", "Anyone can reach it, no sign-in (HomePort only routes)"));
        }
        else if (hasLan && rest.Lan != rest.Elsewhere)
        {
            lines.Add(new($"On your LAN ({Networks(route.LanNetworks)})", Describe(rest.Lan, route, names)));
            lines.Add(new("Elsewhere", Describe(rest.Elsewhere, route, names)));
        }
        else
        {
            var needsLan = app.Mode is GateMode.Lan or GateMode.LanOnly || app.PathRules.Any(rule => rule.Access == GatePathAccess.LanOnly);
            lines.Add(new("Everywhere", Describe(rest.Elsewhere, route, names) + (needsLan && !hasLan ? " (no LAN networks are set, so nobody counts as on your LAN)" : string.Empty)));
        }

        var lanBypass = hasLan && rest.Lan != rest.Elsewhere && rest.Lan.Verdict == GateVerdict.Anyone;
        foreach (var part in parts.Skip(1))
        {
            lines.Add(new(string.Join(", ", part.Paths), Text(part)));
        }

        // Spellings the gate answers more strictly than the lines above say: whenever a backend could read a path another
        // way it takes every answer that might apply. Another letter case of a rule's path, and paths with %-escapes,
        // backslashes, ";", "//" and the like. Each is a real path, so the summary can be checked against the gate.
        foreach (var named in parts.Skip(1).ToList())
        {
            foreach (var path in named.Paths)
            {
                var other = OtherCases(path, paths).FirstOrDefault(other => !paths.Contains(other, StringComparer.Ordinal) && !SameAnswer(Part([other], other), named));
                if (other is not null && !parts.Any(part => part.Paths.Contains(other, StringComparer.Ordinal)))
                {
                    var variant = Part([other], other);
                    parts.Add(variant);
                    lines.Add(new($"{path} in another letter case ({other})", Text(variant)));
                }
            }
        }

        var odd = Part([OddPath], OddPath);
        if (parts.Any(part => !SameAnswer(part, odd)))
        {
            parts.Add(odd);
            lines.Add(new("Paths with %-escapes, \\, ;, // or a part ending in a dot", Text(odd)));
        }

        if (unfinishedRules > 0)
        {
            lines.Add(new("Not counted yet", unfinishedRules == 1 ? "a path rule that isn't finished" : $"{unfinishedRules.ToString(CultureInfo.InvariantCulture)} path rules that aren't finished"));
        }

        return new GateSummary(parts, lines);

        string Text(GateSummaryPart part) => part.Lan == part.Elsewhere
            ? Describe(part.Elsewhere, route, names) + (lanBypass && part.Lan.Verdict == GateVerdict.SignIn ? ", even on your LAN" : string.Empty)
            : $"on your LAN {Describe(part.Lan, route, names)}; elsewhere {Describe(part.Elsewhere, route, names)}";
    }

    /// <summary>A path backends could read more than one way (<see cref="GatePathRules.Segments"/>), standing for all of them.</summary>
    internal const string OddPath = "/odd;path";

    private static bool SameAnswer(GateSummaryPart a, GateSummaryPart b) => a.Lan == b.Lan && a.Elsewhere == b.Elsewhere;

    // Spellings to try, likeliest first: all in the other case, only the part below another rule's path (/api/HEALTH), and
    // one letter changed (/Admin), which is what's left when /admin and /ADMIN both have rules.
    private static IEnumerable<string> OtherCases(string path, IReadOnlyList<string> rules)
    {
        if (OtherCase(path) is { } all)
        {
            yield return all;
        }

        foreach (var above in rules.Where(rule => path.Length > rule.Length && path[rule.Length] == '/' && path.StartsWith(rule, StringComparison.Ordinal)))
        {
            if (OtherCase(path[above.Length..]) is { } below)
            {
                yield return above + below;
            }
        }

        for (var i = 0; i < path.Length; i++)
        {
            if (OtherCase(path[i..(i + 1)]) is { } letter)
            {
                yield return path[..i] + letter + path[(i + 1)..];
                yield break;
            }
        }
    }

    /// <summary>The path in capitals, or in small letters when it already is in capitals; null when it has no letters.</summary>
    private static string? OtherCase(string path)
    {
        var upper = path.ToUpperInvariant();
        var other = upper != path ? upper : path.ToLowerInvariant();
        return other == path ? null : other;
    }

    /// <summary>The summary of what the admin form holds now, as if it were saved (fields that can't be saved yet count as empty).</summary>
    public static GateSummary ForForm(GateAppForm form, IReadOnlyList<IPNetwork> globalLan, GateNames names)
    {
        var usable = form.PathRules.Where(rule => GatePathRules.PrefixError(rule.Prefix) is null && Enum.IsDefined(rule.Access)).ToList();
        var rules = GatePathRules.Parse(usable).Rules;
        var app = new GatedApp
        {
            Host = "summary.invalid",
            BackendUrl = Placeholder,
            Mode = Enum.IsDefined(form.Mode) ? form.Mode : GateMode.Gate,
            MinGroupId = form.MinGroupId,
            AllowedUserIds = [.. form.AllowedUserIds.Distinct()],
            AllowedGroupIds = [.. form.AllowedGroupIds.Distinct()],
            LanCidrs = GateRules.SplitList(form.LanCidrs),
            PathPrefixes = GateRules.ParsePathPrefixes(form.PathPrefixes).Prefixes,
            PathRules = rules,
        };
        return For(app, globalLan, names, form.PathRules.Count - rules.Count);
    }

    /// <summary>The words for a mode, the same in every OwnWaters app (docs/glossary.md there), as the admin page shows it (the import file's own words are in <see cref="GateImport.ModeName"/>).</summary>
    public static string ModeLabel(GateMode mode) => mode switch
    {
        GateMode.Lan => "No sign-in at home, sign-in from outside",
        GateMode.LanOnly => "Only from home, no sign-in",
        GateMode.Paths => "Sign-in only on some paths",
        GateMode.Open => "Anyone on the internet, no sign-in",
        _ => "Everyone signs in",
    };

    /// <summary>The table's Sign-in: "Everyone signs in · 2 path rules".</summary>
    public static string ModeText(GatedApp app) =>
        ModeLabel(app.Mode) + (app.PathRules.Count > 0 ? " · " + HumanText.Count(app.PathRules.Count, "path rule") : string.Empty);

    /// <summary>A group level's name: "User", "Anyone signed in", or "Group 7" for one that no longer exists.</summary>
    public static string GroupLabel(int id, GateNames names) =>
        id == GroupLevels.AnySignedIn ? "Anyone signed in"
        : names.Groups.FirstOrDefault(group => group.Id == id).Name is { } name ? name
        : string.Create(CultureInfo.InvariantCulture, $"Group {id}");

    /// <summary>
    /// The table's Who gets in: the group's name where a sign-in decides ("User"), with whoever the allow lists
    /// add ("User and bob", "User and 3 more"; <see cref="AllowedToo"/> has their names) and where that is when it isn't
    /// everywhere, and "Anyone" where none does. The tooltip next to it (<see cref="Lines"/>) has the path rules.
    /// </summary>
    public static string WhoText(GatedApp app, GateNames names) => app.Mode switch
    {
        GateMode.Open => "Anyone",
        GateMode.LanOnly => "Anyone at home",
        GateMode.Lan => $"{Allowed(app, names)}, from outside",
        GateMode.Paths => $"{Allowed(app, names)}, on those paths",
        _ => Allowed(app, names),
    };

    private static string Allowed(GatedApp app, GateNames names)
    {
        var group = GroupLabel(app.MinGroupId, names);
        return AllowedToo(app, names) switch
        {
            [] => group,
            [var only] => $"{group} and {only}",
            var several => $"{group} and {several.Count.ToString(CultureInfo.InvariantCulture)} more",
        };
    }

    /// <summary>Everyone the app's allow lists add to its group, by name: "bob", "the Family group".</summary>
    public static IReadOnlyList<string> AllowedToo(GatedApp app, GateNames names) =>
        [.. UserNames(app.AllowedUserIds, names), .. GroupNames(app.MinGroupId, app.AllowedGroupIds, names).Select(name => $"the {name} group")];

    /// <summary>"bob is blocked", "bob and carol are blocked": who the allow list names but can't sign in, or null.</summary>
    public static string? BlockedText(GatedApp app, GateNames names) =>
        NamesOf(app.AllowedUserIds.Where(names.Blocked.Contains), names) is { Count: > 0 } blocked
            ? $"{Sentence(blocked)} {(blocked.Count == 1 ? "is" : "are")} blocked"
            : null;

    private static List<string> UserNames(IEnumerable<int> users, GateNames names) =>
        NamesOf(users.Where(id => !names.Blocked.Contains(id)), names);

    private static List<string> NamesOf(IEnumerable<int> users, GateNames names) =>
        users.Distinct().Select(id => names.Users.GetValueOrDefault(id)).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList();

    // Not the ones the threshold already covers, nor ones that no longer exist.
    private static List<string> GroupNames(int minGroupId, IEnumerable<int> groups, GateNames names) =>
        groups.Distinct().Where(id => id > minGroupId && names.Groups.Any(group => group.Id == id)).Order().Select(id => GroupLabel(id, names)).ToList();

    /// <summary>"Admins only", "Admin → User", "any signed-in user except the Guest group": who a group threshold lets in.</summary>
    public static string Groups(int minGroupId, GateNames names) => minGroupId switch
    {
        GroupLevels.AnySignedIn => $"any signed-in user except the {GroupLabel(GroupLevels.Guest, names)} group",
        GroupLevels.Admin => "Admins only",
        _ => $"{GroupLabel(GroupLevels.Admin, names)} → {GroupLabel(minGroupId, names)}",
    };

    /// <summary>
    /// Who a threshold and the allow lists let in: "Admins only", "Admin → User, plus bob and the Family group", "any
    /// signed-in user except the Guest group" (998 is every group but Guest, 999: GroupLevels.Allows). Allow-listed groups
    /// the threshold already covers aren't named.
    /// </summary>
    public static string Threshold(int minGroupId, IEnumerable<int> users, IEnumerable<int> groups, GateNames names)
    {
        if (minGroupId == GroupLevels.AnySignedIn)
        {
            var groupList = groups.ToList();
            if (groupList.Contains(GroupLevels.Guest))
            {
                return $"any signed-in user, the {GroupLabel(GroupLevels.Guest, names)} group included";
            }

            var people = Also(minGroupId, users, groupList, names);
            return people is null ? Groups(minGroupId, names) : $"{Groups(minGroupId, names)}, plus {people}";
        }

        var also = Also(minGroupId, users, groups, names);
        var who = minGroupId == GroupLevels.Admin && also is not null ? "Admins" : Groups(minGroupId, names);
        return also is null ? who : $"{who}, plus {also}";
    }

    /// <summary>
    /// Who a sign-in lets in: "Admins only, signed in", "Admin → User, plus bob and the Family group, signed in", "any
    /// signed-in user except the Guest group".
    /// </summary>
    public static string SignedIn(int minGroupId, IEnumerable<int> users, IEnumerable<int> groups, GateNames names) =>
        Threshold(minGroupId, users, groups, names) + (minGroupId == GroupLevels.AnySignedIn ? string.Empty : ", signed in");

    /// <summary>"bob, carol and the Family group": the allow lists in words, or null when they add nobody.</summary>
    public static string? Also(int minGroupId, IEnumerable<int> users, IEnumerable<int> groups, GateNames names)
    {
        var userNames = UserNames(users, names);
        var groupNames = GroupNames(minGroupId, groups, names);
        var items = userNames.Take(NamedUsers).ToList();
        if (userNames.Count > NamedUsers)
        {
            items.Add($"{(userNames.Count - NamedUsers).ToString(CultureInfo.InvariantCulture)} more");
        }

        if (groupNames.Count > 0)
        {
            items.Add(groupNames.Count == 1 ? $"the {groupNames[0]} group" : $"the {Sentence(groupNames)} groups");
        }

        return items.Count == 0 ? null : Sentence(items);
    }

    private static string Describe(GateWho who, GateRoute route, GateNames names) => who.Verdict switch
    {
        GateVerdict.Anyone => "anyone, no sign-in",
        GateVerdict.Refused => "refused, even signed in",
        _ => SignedIn(who.MinGroupId, who.UseAllowLists ? route.AllowedUserIds : Enumerable.Empty<int>(), who.UseAllowLists ? route.AllowedGroupIds : Enumerable.Empty<int>(), names),
    };

    private static string Networks(IReadOnlyList<IPNetwork> networks) =>
        string.Join(", ", networks.Take(NamedNetworks).Select(network => network.ToString())) +
        (networks.Count > NamedNetworks ? $" +{(networks.Count - NamedNetworks).ToString(CultureInfo.InvariantCulture)} more" : string.Empty);

    private static string Sentence(List<string> items) =>
        items.Count <= 1 ? string.Concat(items) : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";

    // The gate only skips an app whose backend URL doesn't parse; who gets in doesn't depend on it.
    private static GatedApp Copy(GatedApp app) => new()
    {
        Host = app.Host,
        BackendUrl = Placeholder,
        Mode = app.Mode,
        MinGroupId = app.MinGroupId,
        AllowedUserIds = app.AllowedUserIds,
        AllowedGroupIds = app.AllowedGroupIds,
        LanCidrs = app.LanCidrs,
        PathPrefixes = app.PathPrefixes,
        PathRules = app.PathRules,
    };
}
