using HomePort.Data;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Whether a change lets somebody reach a path of an app without signing in who couldn't before, on the LAN or away from
/// it, asked of the gate's own rules (<see cref="GatePathRules.Access"/>) for the app as it was and as it will be.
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
        return Probes(then is null ? [now] : [then, now]).Any(path =>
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

    private static (bool Lan, bool Away) Free(GateRoute route, string path)
    {
        var access = GatePathRules.Access(route, new PathString(path));
        return (!access.NeedsSignIn(lan: true), !access.Refuses(lan: false) && !access.NeedsSignIn(lan: false));
    }

    /// <summary>
    /// One path for each way the rules can answer. An answer depends on the longest rule that matches ignoring case and on
    /// the longest one that matches as written, so each named path is asked about with its start written as each rule above
    /// it has it and the rest both as named and as nobody has it, and with a page below it.
    /// </summary>
    private static HashSet<string> Probes(GateRoute[] routes)
    {
        List<string[]> named =
        [
            [],
            .. routes.SelectMany(route => route.PathRules.Select(rule => rule.Segments)),
            .. routes.SelectMany(route => route.PathPrefixes).Select(GatePathRules.Segments).OfType<string[]>(),
        ];
        named = [.. named.DistinctBy(segments => string.Join('/', segments), StringComparer.Ordinal)];
        var paths = named.Select(segments => string.Join('/', segments)).ToHashSet(StringComparer.Ordinal);
        var spellings = named.SelectMany(segments => segments).ToHashSet(StringComparer.Ordinal);

        var probes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in named)
        {
            var unnamed = path.Select(segment => Spellings(segment).FirstOrDefault(way => !spellings.Contains(way))).ToArray();
            foreach (var start in named.Where(start => start.Length <= path.Length && start.Zip(path).All(pair => string.Equals(pair.First, pair.Second, StringComparison.OrdinalIgnoreCase))))
            {
                Add([.. start, .. path.Skip(start.Length)]);
                var other = start.ToList();
                for (var i = start.Length; i < path.Length; i++)
                {
                    // Every spelling of a short name may be taken; then one that at least doesn't end a named path here.
                    other.Add(unnamed[i] ?? Spellings(path[i]).FirstOrDefault(way => !paths.Contains(string.Join('/', [.. other, way]))) ?? path[i]);
                }

                Add(other);
            }
        }

        return probes;

        void Add(IReadOnlyCollection<string> segments)
        {
            probes.Add("/" + string.Join('/', segments));
            probes.Add("/" + string.Join('/', [.. segments, PageBelow]));
        }
    }

    /// <summary>The segment as it is and with its letters in upper and lower case every other way (the first few letters of a long one).</summary>
    private static IEnumerable<string> Spellings(string segment)
    {
        var letters = Enumerable.Range(0, segment.Length).Where(i => Other(segment[i]) != segment[i]).Take(16).ToArray();
        for (var ways = 0; ways < 1 << letters.Length; ways++)
        {
            var chars = segment.ToCharArray();
            for (var bit = 0; bit < letters.Length; bit++)
            {
                if (((ways >> bit) & 1) == 1)
                {
                    chars[letters[bit]] = Other(chars[letters[bit]]);
                }
            }

            yield return new string(chars);
        }

        static char Other(char letter) => char.IsUpper(letter) ? char.ToLowerInvariant(letter) : char.ToUpperInvariant(letter);
    }
}
