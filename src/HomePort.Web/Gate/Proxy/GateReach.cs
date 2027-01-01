using System.Text;
using HomePort.Data;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Whether a change lets somebody reach a path of an app without signing in who couldn't before, on the LAN or away from
/// it, asked of the gate's own rules (<see cref="GatePathRules.Access"/>) for the app as it was and as it will be.
/// It may say yes once too often, never no when it isn't sure.
/// </summary>
internal static class GateReach
{
    private const string PageBelow = "homeport-check";

    /// <param name="before">Null for a new app: nobody reached it.</param>
    /// <param name="after">
    /// The app as it will be. One that's turned on with it was reached by nobody before either. One that stays off is
    /// compared as if it were on, so its rules ask when they change.
    /// </param>
    public static bool OpensMore(GatedApp? before, GatedApp after)
    {
        if (Route(after) is not { } now)
        {
            return false;
        }

        var then = before is null || (after.Enabled && !before.Enabled) ? null : Route(before);
        if (then is not null && SameRules(then, now))
        {
            return false;
        }

        if (Named(then is null ? [now] : [then, now]) is not { } named)
        {
            return true;
        }

        return Probes(named).Any(path =>
        {
            var (lan, away) = Free(now, path);
            if (!lan && !away)
            {
                return false;
            }

            var (lanBefore, awayBefore) = then is null ? default : Free(then, path);
            return (lan && !lanBefore) || (away && !awayBefore);
        });

        static GateRoute? Route(GatedApp app) => GateConfig.ToRoute(app, [], null, [], 0);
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
    /// The paths the rules name, or null when a few probes can't cover every answer: two of them, or the start of two,
    /// differ only in capitals (a request can then match one rule as written and another ignoring case, in many ways),
    /// one has letters whose capitals aren't plain, or one can't be read.
    /// </summary>
    private static List<string[]>? Named(GateRoute[] routes)
    {
        var named = new List<string[]> { Array.Empty<string>() };
        var written = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in routes.SelectMany(route => route.PathRules.Select(rule => rule.Prefix).Concat(route.PathPrefixes)))
        {
            if (!Ascii.IsValid(path) || GatePathRules.Segments(path) is not { } segments)
            {
                return null;
            }

            for (var length = 1; length <= segments.Length; length++)
            {
                var start = string.Join('/', segments[..length]);
                if (!written.TryAdd(start, start) && written[start] != start)
                {
                    return null;
                }
            }

            named.Add(segments);
        }

        return named;
    }

    /// <summary>
    /// One path for each way the rules can answer. An answer depends on the longest rule that matches ignoring case and on
    /// the longest one that matches as written, so each named path is asked about with its start written as each rule above
    /// it has it and the rest both as named and in other capitals, and with a page below it.
    /// </summary>
    private static HashSet<string> Probes(List<string[]> named)
    {
        var probes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in named)
        {
            foreach (var start in named.Where(start => start.Length <= path.Length && start.SequenceEqual(path.Take(start.Length), StringComparer.Ordinal)))
            {
                var probe = "/" + string.Join('/', [.. start, .. path.Skip(start.Length).Select(OtherCapitals)]);
                probes.Add(probe);
                probes.Add($"{probe.TrimEnd('/')}/{PageBelow}");
            }
        }

        return probes;
    }

    private static string OtherCapitals(string segment) =>
        string.Concat(segment.Select(letter => char.IsAsciiLetterUpper(letter) ? char.ToLowerInvariant(letter) : char.ToUpperInvariant(letter)));
}
