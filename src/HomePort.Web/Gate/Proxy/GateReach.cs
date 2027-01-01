using System.Text;
using HomePort.Data;
using HomePort.Web.Admin.Audit;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// What a change lets somebody reach of an app without signing in who couldn't before, on the LAN or away from it, asked
/// of the gate's own rules (<see cref="GatePathRules.Access"/>) for the app as it was and as it will be. Both the
/// question before the save and the audit entries and alert after it (<see cref="GateAdmin.Opening"/>) come from this.
/// </summary>
internal static class GateReach
{
    private const string PageBelow = "homeport-check";

    /// <param name="before">Null for a new app: nobody reached it.</param>
    /// <param name="after">
    /// The app as it will be. One that's turned on with it was reached by nobody before either. One that stays off is
    /// compared as if it were on, so its rules ask when they change.
    /// </param>
    public static GateReached Compare(GatedApp? before, GatedApp after)
    {
        before = after.Enabled && before?.Enabled == false ? null : before;
        if (Route(after) is not { } now)
        {
            return GateReached.Nothing;
        }

        var then = before is null ? null : Route(before);
        if (then is not null && SameRules(then, now))
        {
            return GateReached.Nothing;
        }

        // The app's own lists, in the order they were typed: the first ones are named in the audit log.
        string[] named =
        [
            .. after.PathRules.Select(rule => rule.Prefix).Concat(before?.PathRules.Select(rule => rule.Prefix) ?? [])
                .Concat(before?.PathPrefixes ?? []).Concat(after.PathPrefixes).Where(path => path.StartsWith('/')).Distinct(StringComparer.Ordinal),
        ];
        var sure = IsSure(named);
        List<string> anyone = [], lan = [];
        var page = Unnamed(named);
        foreach (var (shown, probe) in Probes(named, sure, page))
        {
            var free = Free(now, probe);
            var was = then is null ? default : Free(then, probe);
            if (free.Away && !was.Away)
            {
                anyone.Add(shown);
            }
            else if (free.Lan && !was.Lan)
            {
                lan.Add(shown);
            }
        }

        var everything = "/" + page;
        return new GateReached(
            [.. anyone.Distinct(StringComparer.OrdinalIgnoreCase)],
            [.. lan.Except(anyone, StringComparer.OrdinalIgnoreCase)],
            sure,
            Everything: Free(now, everything).Away && (then is null || !Free(then, everything).Away),
            MayOpen: !sure && MayOpen(then, now, lan: false),
            MayOpenOnLan: !sure && MayOpen(then, now, lan: true),
            Changed: sure ? [] : Changed(before, after, named, orNone: anyone.Count > 0));

        static GateRoute? Route(GatedApp app) => GateConfig.ToRoute(app, [], null, [], 0);
    }

    // A page that no rule names, before or after, whatever its capitals.
    private static string Unnamed(string[] named)
    {
        var page = PageBelow;
        while (named.Any(path => path.Contains(page, StringComparison.OrdinalIgnoreCase)))
        {
            page += "-x";
        }

        return page;
    }

    // The paths whose rules changed; with only another mode, all of them. Without the ones that only need sign-in now, as
    // that opens nothing, unless it leaves none and there has to be one.
    private static List<string> Changed(GatedApp? before, GatedApp after, string[] named, bool orNone)
    {
        var (then, now) = (Rules(before), Rules(after));
        List<string> changed = [.. named.Where(path => !then[path].SequenceEqual(now[path]))];
        var groups = (changed.Count > 0 ? changed : [.. named]).GroupBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        List<string> may = [.. groups.Where(group => group.Any(path => !now[path].Contains(GatePathAccess.SignIn))).Select(group => group.Key)];
        return may.Count > 0 || orNone ? may : [.. groups.Select(group => group.Key)];

        static ILookup<string, GatePathAccess?> Rules(GatedApp? app) =>
            (app?.PathRules.Select(rule => (Path: rule.Prefix, Access: (GatePathAccess?)rule.Access)) ?? [])
                .Concat(app?.PathPrefixes.Select(path => (Path: path, Access: (GatePathAccess?)null)) ?? [])
                .ToLookup(rule => rule.Path, rule => rule.Access, StringComparer.Ordinal);
    }

    private static bool SameRules(GateRoute then, GateRoute now) =>
        then.Mode == now.Mode && then.PathPrefixes.SequenceEqual(now.PathPrefixes, StringComparer.Ordinal) &&
        then.PathRules.Select(rule => (rule.Prefix, rule.Access, rule.MinGroupId)).SequenceEqual(now.PathRules.Select(rule => (rule.Prefix, rule.Access, rule.MinGroupId)));

    private static (bool Lan, bool Away) Free(GateRoute route, string path)
    {
        var access = GatePathRules.Access(route, new PathString(path));
        return (!access.NeedsSignIn(lan: true), !access.Refuses(lan: false) && !access.NeedsSignIn(lan: false));
    }

    /// <summary>
    /// Whether a few probes cover every answer. Not when two of the paths, or the start of two, differ only in capitals
    /// (a request can then match one rule as written and another ignoring case, in many ways), or when one has letters
    /// whose capitals aren't plain or can't be read.
    /// </summary>
    private static bool IsSure(string[] named)
    {
        var written = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in named)
        {
            if (!Ascii.IsValid(path) || GatePathRules.Segments(path) is not { } segments)
            {
                return false;
            }

            for (var length = 1; length <= segments.Length; length++)
            {
                var start = string.Join('/', segments[..length]);
                if (!written.TryAdd(start, start) && written[start] != start)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// One path for each way the rules can answer, and the name to show for it. An answer depends on the longest rule that
    /// matches ignoring case and on the longest one that matches as written, so each named path is asked about with its
    /// start written as each rule above it has it and the rest both as named and in other capitals, and with a page below
    /// it. When that can't cover everything (<see cref="IsSure"/>), the usual other spellings are asked about too.
    /// </summary>
    private static IEnumerable<(string Shown, string Probe)> Probes(string[] named, bool sure, string page)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        string[][] starts = [.. named.Select(GatePathRules.Segments).OfType<string[]>(), []];
        foreach (var path in named)
        {
            IEnumerable<string> spellings = sure ? [path] : Spellings(path);
            if (GatePathRules.Segments(path) is { } segments)
            {
                spellings = spellings.Concat(starts
                    .Where(start => start.Length <= segments.Length && start.SequenceEqual(segments.Take(start.Length), StringComparer.OrdinalIgnoreCase))
                    .SelectMany(start => new[]
                    {
                        "/" + string.Join('/', [.. start, .. segments.Skip(start.Length)]),
                        "/" + string.Join('/', [.. start, .. segments.Skip(start.Length).Select(OtherCapitals)]),
                    }));
            }

            foreach (var spelling in spellings.Where(asked.Add))
            {
                // A path that looks like it holds a secret keeps its own spelling, which the audit log knows not to write.
                var shown = AuditRedaction.LooksSecret(path) ? path : spelling;
                yield return (shown, spelling);
                yield return (shown, $"{spelling.TrimEnd('/')}/{page}");
            }
        }

        if (!named.Contains("/"))
        {
            yield return ("/", "/");
            yield return ("/", "/" + page);
        }
    }

    // In lower and upper case, and with a capital first or only the first one small, in one part or in all of them.
    private static IEnumerable<string> Spellings(string path)
    {
        var parts = path.Split('/');
        yield return path;
        yield return path.ToLowerInvariant();
        yield return path.ToUpperInvariant();
        foreach (var write in new Func<string, string>[] { CapitalFirst, SmallFirst })
        {
            for (var index = 1; index < parts.Length; index++)
            {
                var only = index;
                yield return string.Join('/', parts.Select((part, i) => i == only ? write(part) : part));
            }

            yield return string.Join('/', parts.Select(write));
        }

        static string CapitalFirst(string part) => part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant();

        static string SmallFirst(string part) => part.Length == 0 ? part : char.ToLowerInvariant(part[0]) + part[1..].ToUpperInvariant();
    }

    private static string OtherCapitals(string segment) =>
        string.Concat(segment.Select(letter => char.IsAsciiLetterUpper(letter) ? char.ToLowerInvariant(letter) : char.ToUpperInvariant(letter)));

    /// <summary>
    /// False when the rules themselves show that no path opens, whatever its capitals. A path's answer is the stricter of
    /// the two rules it matches, so it's enough that neither gets looser: the app's mode and every rule that stays let in
    /// nobody new, a new rule that's open only takes paths from open ones, and a rule that's gone either was open or leaves
    /// its paths to rules that aren't. Only a rule above another one, ignoring case, can take its paths.
    /// </summary>
    private static bool MayOpen(GateRoute? then, GateRoute now, bool lan)
    {
        // Where only some paths need sign-in, the mode's own answer depends on the path: taken as open now, closed before.
        var modeNow = ModeFree(now, lan, somePaths: true);
        if (then is null)
        {
            return modeNow || now.PathRules.Any(rule => RuleFree(now, rule, lan, modeNow));
        }

        var modeThen = ModeFree(then, lan, somePaths: false);
        var modeKeeps = modeThen || !modeNow ||
            (then.Mode == now.Mode && then.PathPrefixes.All(path => IsProtected(now, path)));
        // Two whole rules that differ only in capitals can't be saved today; the first one would count.
        if (!modeKeeps || Twice(then) || Twice(now))
        {
            return true;
        }

        var was = then.PathRules.ToDictionary(rule => rule.Prefix, StringComparer.Ordinal);
        var still = now.PathRules.Select(rule => rule.Prefix).ToHashSet(StringComparer.Ordinal);
        return now.PathRules.Where(rule => RuleFree(now, rule, lan, modeNow)).Any(rule => was.TryGetValue(rule.Prefix, out var old)
                ? !RuleFree(then, old, lan, modeThen) && (old.Access, rule.Access) != (GatePathAccess.App, GatePathAccess.App)
                : (!modeThen && !IsMode(rule)) || Above(then, rule).Any(above => !(IsMode(rule) && IsMode(above)) && !RuleFree(then, above, lan, modeThen))) ||
            then.PathRules.Where(rule => !still.Contains(rule.Prefix) && !RuleFree(then, rule, lan, modeThen))
                .Any(rule => (modeNow && !IsMode(rule)) || Above(now, rule).Any(above => !(IsMode(rule) && IsMode(above)) && RuleFree(now, above, lan, modeNow)));

        // It answers as the mode does, which opened nothing (modeKeeps), so to or from the mode or another one of these is no change.
        static bool IsMode(GateRouteRule rule) => rule.Access == GatePathAccess.App;

        static bool Twice(GateRoute route) => route.PathRules.DistinctBy(rule => rule.Prefix, StringComparer.OrdinalIgnoreCase).Count() < route.PathRules.Count;

        static IEnumerable<GateRouteRule> Above(GateRoute route, GateRouteRule rule) => route.PathRules.Where(above =>
            above.Segments.Length <= rule.Segments.Length && above.Segments.SequenceEqual(rule.Segments.Take(above.Segments.Length), StringComparer.OrdinalIgnoreCase));
    }

    // Whether everything under this path needs sign-in, as the gate matches it. Without empty parts: the gate skips those in
    // its list, but takes a request with one as protected whatever the list says.
    private static bool IsProtected(GateRoute route, string path) =>
        GateRules.IsProtectedPath(new PathString("/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries))), route.PathPrefixes);

    private static bool ModeFree(GateRoute route, bool lan, bool somePaths) => route.Mode switch
    {
        GateMode.Open => true,
        GateMode.Lan or GateMode.LanOnly => lan,
        GateMode.Paths => somePaths && !IsProtected(route, "/"),
        _ => false,
    };

    private static bool RuleFree(GateRoute route, GateRouteRule rule, bool lan, bool mode) => rule.Access switch
    {
        GatePathAccess.Public => lan || route.Mode != GateMode.LanOnly,
        GatePathAccess.LanOnly => lan,
        GatePathAccess.SignIn => false,
        _ => mode,
    };
}

/// <summary>What a change opens without signing in (<see cref="GateReach.Compare"/>).</summary>
/// <param name="Anyone">Paths anyone reaches now, from anywhere, and didn't before, also if they were open on the LAN.</param>
/// <param name="Lan">Paths that open on the LAN only.</param>
/// <param name="Sure">Whether these are all of them; with names that differ only in capitals there may be more.</param>
/// <param name="Everything">A page no rule names opens to anyone.</param>
/// <param name="MayOpen">Not <paramref name="Sure"/>, and the rules don't rule out that something opens to anyone.</param>
/// <param name="MayOpenOnLan">The same on the LAN.</param>
/// <param name="Changed">When not <paramref name="Sure"/>: the paths whose rules changed.</param>
internal sealed record GateReached(
    IReadOnlyList<string> Anyone, IReadOnlyList<string> Lan, bool Sure, bool Everything, bool MayOpen, bool MayOpenOnLan, IReadOnlyList<string> Changed)
{
    public static GateReached Nothing { get; } = new([], [], true, false, false, false, []);

    /// <summary>Whether to ask first: something opens, or it can't be told.</summary>
    public bool Asks => !Sure || Anyone.Count > 0 || Lan.Count > 0;
}
