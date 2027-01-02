using System.Net;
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

        var named = Named(before, after);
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
            EverythingOnLan: Free(now, everything).Lan && (then is null || !Free(then, everything).Lan),
            MayOpen: sure ? [] : MayOpen(then, now, lan: false, all),
            MayOpenOnLan: sure ? [] : MayOpen(then, now, lan: true, all));

        List<string> all() => Changed(before, after, named, orNone: anyone.Count > 0);

        static GateRoute? Route(GatedApp app) => GateConfig.ToRoute(app, [], null, [], 0);
    }

    /// <summary>
    /// What makes an app less strict than it was, by what the gate does and not by which fields changed: null when nothing
    /// does, and something when it can't be told. It's what <see cref="Compare"/> finds, and what that leaves out because
    /// nobody gets in without signing in there or on other networks than before.
    /// </summary>
    /// <param name="before">Null for a new app.</param>
    /// <param name="lanBefore">The gate's own LAN networks as they were, for an app without a list of its own.</param>
    /// <param name="lanAfter">The same as they will be: an import can change them too.</param>
    public static GateLoosened? Loosened(GatedApp? before, GatedApp after, IReadOnlyList<IPNetwork> lanBefore, IReadOnlyList<IPNetwork> lanAfter)
    {
        var reached = Compare(before, after);
        var (away, networks, off) = (false, false, false);
        if (before is not null && GateConfig.ToRoute(before, lanBefore, null, [], 0) is { } then && GateConfig.ToRoute(after, lanAfter, null, [], 0) is { } now)
        {
            // Also for an app that was off, so turning it off first doesn't hide it.
            var named = Named(before, after);
            away = Probes(named, IsSure(named), Unnamed(named)).Any(path => Refused(then, path.Probe) && !Refused(now, path.Probe));
            // The gate's own list asks for itself, so only when the app's changed. Where nothing goes by the LAN, more of them
            // let nobody in, and what makes it go by the LAN later asks then.
            networks = (now.Mode is GateMode.Lan or GateMode.LanOnly || now.PathRules.Any(rule => rule.Access == GatePathAccess.LanOnly)) &&
                !before.LanCidrs.SequenceEqual(after.LanCidrs, StringComparer.Ordinal) && now.LanNetworks.Any(network => !HomeNetwork.Covers(then.LanNetworks, network));
            // Another proxy that asks with app=auto gets the group check for an app that's off (docs/forward-auth.md), and
            // that one lets people in from anywhere.
            off = before.Enabled && !after.Enabled && before.PathPrefix is null &&
                (then.Mode == GateMode.LanOnly || then.PathRules.Any(rule => rule.Access == GatePathAccess.LanOnly));
        }

        return reached.Asks || away || networks || off ? new GateLoosened(after.Host + after.PathPrefix, reached, away, networks, off, after.Enabled) : null;

        static bool Refused(GateRoute route, string path) => GatePathRules.Access(route, new PathString(path)).Refuses(lan: false);
    }

    // The app's own lists, in the order they were typed: the first ones are named in the audit log.
    private static string[] Named(GatedApp? before, GatedApp after) =>
    [
        .. after.PathRules.Select(rule => rule.Prefix).Concat(before?.PathRules.Select(rule => rule.Prefix) ?? [])
            .Concat(before?.PathPrefixes ?? []).Concat(after.PathPrefixes).Where(path => path.StartsWith('/')).Distinct(StringComparer.Ordinal),
    ];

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
    /// The paths under which something may open, whatever its capitals: none when the rules themselves show that nothing
    /// does. A path's answer is the stricter of two: of the longest rule that starts it as written (without one, the app's
    /// mode), and of the longest one that starts it in any capitals. So something only opens where one of these was closed
    /// and both let it in now. When the app's mode itself may let in more, it's <paramref name="all"/> that changed.
    /// </summary>
    private static List<string> MayOpen(GateRoute? then, GateRoute now, bool lan, Func<List<string>> all)
    {
        // Where only some paths need sign-in, the mode's own answer depends on the path: taken as open now, closed before.
        var modeNow = ModeFree(now, lan, somePaths: true);
        if (then is null)
        {
            return modeNow || now.PathRules.Any(rule => RuleFree(now, rule, lan, modeNow)) ? all() : [];
        }

        var modeThen = ModeFree(then, lan, somePaths: false);
        var modeKeeps = modeThen || !modeNow ||
            (then.Mode == now.Mode && then.PathPrefixes.All(path => IsProtected(now, path)));
        // Two whole rules that differ only in capitals can't be saved today; the first one would count.
        if (!modeKeeps || Twice(then) || Twice(now))
        {
            return all();
        }

        var was = then.PathRules.ToDictionary(rule => rule.Prefix, StringComparer.Ordinal);
        var still = now.PathRules.Select(rule => rule.Prefix).ToHashSet(StringComparer.Ordinal);
        return [.. now.PathRules.Where(rule => RuleFree(now, rule, lan, modeNow) && (was.TryGetValue(rule.Prefix, out var old) ? MayLoosen(old, rule) : MayOpenNew(rule)))
            .Concat(then.PathRules.Where(rule => !still.Contains(rule.Prefix) && !RuleFree(then, rule, lan, modeThen) && MayOpenWithout(rule)))
            .Select(rule => rule.Prefix).Distinct(StringComparer.OrdinalIgnoreCase)];

        bool MayLoosen(GateRouteRule old, GateRouteRule rule) => !RuleFree(then, old, lan, modeThen) && !(IsMode(old) && IsMode(rule));

        // The paths it takes had the answers of the rules above it. Without one as written, the mode's; without any, no second one.
        bool MayOpenNew(GateRouteRule rule)
        {
            return WasClosed(Above(then, rule, StringComparison.Ordinal)) || (Above(then, rule, StringComparison.OrdinalIgnoreCase) is { } any && WasClosed(any));

            bool WasClosed(GateRouteRule? above) => above is null ? !modeThen && !IsMode(rule) : !(IsMode(above) && IsMode(rule)) && !RuleFree(then, above, lan, modeThen);
        }

        // Its paths go to the rules above it. The ones that matched it only as written keep their other answer, from a rule
        // below it in other capitals: for those a closed rule above it has to be written the same.
        bool MayOpenWithout(GateRouteRule rule)
        {
            return IsOpen(Above(now, rule, StringComparison.OrdinalIgnoreCase)) ||
                (IsOpen(Above(now, rule, StringComparison.Ordinal)) && now.PathRules.Any(below =>
                    below.Segments.Length > rule.Segments.Length && IsAbove(rule, below, StringComparison.OrdinalIgnoreCase) && RuleFree(now, below, lan, modeNow)));

            bool IsOpen(GateRouteRule? above) => above is null ? modeNow && !IsMode(rule) : !(IsMode(above) && IsMode(rule)) && RuleFree(now, above, lan, modeNow);
        }

        // It answers as the mode does, which opened nothing (modeKeeps), so to or from the mode or another one of these is no change.
        static bool IsMode(GateRouteRule rule) => rule.Access == GatePathAccess.App;

        static bool Twice(GateRoute route) => route.PathRules.DistinctBy(rule => rule.Prefix, StringComparer.OrdinalIgnoreCase).Count() < route.PathRules.Count;

        static bool IsAbove(GateRouteRule above, GateRouteRule rule, StringComparison comparison) => above.Segments.Length <= rule.Segments.Length &&
            above.Segments.SequenceEqual(rule.Segments.Take(above.Segments.Length), StringComparer.FromComparison(comparison));

        // The longest one.
        static GateRouteRule? Above(GateRoute route, GateRouteRule rule, StringComparison comparison) =>
            route.PathRules.Where(above => IsAbove(above, rule, comparison)).MaxBy(above => above.Segments.Length);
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
/// <param name="EverythingOnLan">A page no rule names opens on the LAN.</param>
/// <param name="MayOpen">Not <paramref name="Sure"/>: the paths under which the rules don't rule out that something opens to anyone.</param>
/// <param name="MayOpenOnLan">The same on the LAN.</param>
internal sealed record GateReached(
    IReadOnlyList<string> Anyone, IReadOnlyList<string> Lan, bool Sure, bool Everything, bool EverythingOnLan, IReadOnlyList<string> MayOpen, IReadOnlyList<string> MayOpenOnLan)
{
    public static GateReached Nothing { get; } = new([], [], true, false, false, [], []);

    /// <summary>Whether to ask first: something opens, or it can't be told.</summary>
    public bool Asks => !Sure || Anyone.Count > 0 || Lan.Count > 0;
}

/// <summary>What a save makes less strict about an app (<see cref="GateReach.Loosened"/>), and how to say so before it.</summary>
/// <param name="App">The app's address.</param>
/// <param name="Reached">What opens without signing in.</param>
/// <param name="Away">People away from home reach something that only opened at home, even if they have to sign in.</param>
/// <param name="Networks">The app counts more networks as the LAN.</param>
/// <param name="Off">It's turned off, and another proxy that asks HomePort may then let people in from anywhere.</param>
/// <param name="On">The app is on after the save. Otherwise what opens only does once it is.</param>
internal sealed record GateLoosened(string App, GateReached Reached, bool Away, bool Networks, bool Off, bool On)
{
    /// <summary>One short sentence for each thing, the widest first.</summary>
    public string Words => string.Join(" ", Sentences());

    /// <summary>The words for several apps at once, as an import or a plan has them; a plan can have several for one app.</summary>
    public static string? All(IReadOnlyList<GateLoosened> changes)
    {
        const int Shown = 3;
        List<string> apps = [.. changes.GroupBy(change => change.App, StringComparer.Ordinal).Select(app => string.Join(" ", app.Select(change => change.Words).Distinct(StringComparer.Ordinal)))];
        return apps.Count switch
        {
            0 => null,
            <= Shown => string.Join(" ", apps),
            _ => $"{string.Join(" ", apps.Take(Shown))} {(apps.Count == Shown + 1 ? "One more app opens" : $"{apps.Count - Shown} more apps open")} further too.",
        };
    }

    private IEnumerable<string> Sentences()
    {
        var (@this, once) = On ? ("This", "") : ("Once it's on, this", " once it's on");
        if (Reached.Everything)
        {
            yield return $"{@this} lets anyone open {App} without signing in.";
        }
        else if (Reached.Anyone.Count > 0)
        {
            yield return $"{@this} lets anyone open part of {App} without signing in.";
        }
        else if (!Reached.Sure)
        {
            yield return $"HomePort can't tell whether this lets somebody open part of {App} without signing in{once}, because of how its paths are written.";
        }

        if (Reached.Lan.Count > 0 && !Reached.Everything)
        {
            yield return $"{@this} lets everyone on your home network open {(Reached.EverythingOnLan ? App : $"part of {App}")} without signing in.";
        }

        if (Networks)
        {
            yield return $"{@this} counts more networks as your home network for {App}.";
        }

        if (Away && !Reached.Everything)
        {
            yield return $"{@this} lets people away from home reach {App}, or part of it, which only opened at home.";
        }

        if (Off)
        {
            yield return $"{App} only opens at home, or part of it does. If another proxy asks HomePort who may open it, turning it off here can let people in from anywhere.";
        }
    }
}
