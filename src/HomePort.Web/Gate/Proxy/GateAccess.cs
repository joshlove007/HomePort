using HomePort.Data;

namespace HomePort.Web.Gate.Proxy;

/// <summary>How much sign-in a request needs.</summary>
internal enum GateNeed
{
    Open,
    SignInUnlessLan,
    SignIn,
}

/// <summary>
/// What a request to a gated app needs, from the app's mode and its path rules: <see cref="LanOnly"/> refuses anyone off
/// the LAN, <see cref="Need"/> says who must sign in, and <see cref="MinGroupId"/> and <see cref="UseAllowLists"/> who
/// is allowed then (also who is named to the app on an open path).
/// </summary>
internal readonly record struct GateAccess(GateNeed Need, bool LanOnly, int MinGroupId, bool UseAllowLists)
{
    /// <summary>Open to everyone, LAN or not: the only answers a shared cache may keep.</summary>
    public bool IsPublic => Need == GateNeed.Open && !LanOnly;

    /// <summary>A client on the LAN (<paramref name="lan"/>) or off it is refused outright: signing in wouldn't help.</summary>
    public bool Refuses(bool lan) => LanOnly && !lan;

    /// <summary>The client has to be signed in and allowed (<see cref="GateRules.IsAllowed"/>) to pass.</summary>
    public bool NeedsSignIn(bool lan) => Need == GateNeed.SignIn || (Need == GateNeed.SignInUnlessLan && !lan);

    /// <summary>Both at once: the stricter need, LAN-only if either is, the more privileged group.</summary>
    public GateAccess And(GateAccess other)
    {
        var need = (GateNeed)Math.Max((int)Need, (int)other.Need);
        var lanOnly = LanOnly || other.LanOnly;
        if (Need == GateNeed.Open)
        {
            return other with { Need = need, LanOnly = lanOnly };
        }

        return other.Need == GateNeed.Open
            ? this with { Need = need, LanOnly = lanOnly }
            : new GateAccess(need, lanOnly, Math.Min(MinGroupId, other.MinGroupId), UseAllowLists && other.UseAllowLists);
    }
}

/// <summary>A <see cref="GatePathRule"/> as the gate matches it: the prefix split into its segments once.</summary>
internal sealed record GateRouteRule(string Prefix, string[] Segments, GatePathAccess Access, int? MinGroupId);

/// <summary>
/// Path rules (docs/gate.md "Path rules"): which <see cref="GateAccess"/> a request path gets, and what an admin may
/// enter as a rule.
/// </summary>
internal static class GatePathRules
{
    public const int MaxRules = 50;
    public const int MaxPrefixLength = 200;

    /// <summary>
    /// The access for <paramref name="path"/> (the request's decoded path). Without rules it is the app's mode. With
    /// rules the longest matching prefix wins, compared case-sensitively after <c>.</c> and <c>..</c> segments are
    /// resolved; a path that matches a rule only when case is ignored gets both answers at once (a backend that ignores
    /// case must not open <c>/ADMIN</c>), and a path a backend might read differently than HomePort gets every rule's
    /// and the app's answer at once (see <see cref="Segments"/>).
    /// </summary>
    public static GateAccess Access(GateRoute route, PathString path)
    {
        var access = RulesAccess(route, path);

        // Rules on a LAN-only app only ever narrow it for LAN clients: nobody else gets in anyway.
        return route.Mode == GateMode.LanOnly ? access with { LanOnly = true } : access;
    }

    // A '%' left after decoding makes a path ambiguous (Segments), so it gets every rule and the mode at once.
    private static readonly PathString AnyReading = new("/%");

    /// <summary>
    /// The access when the path isn't known (a forward-auth check whose proxy didn't say which page was asked for): the
    /// strictest one, as for a path backends could read in every way, so no rule can be skipped by leaving it out.
    /// </summary>
    public static GateAccess UnknownPathAccess(GateRoute route) => Access(route, AnyReading);

    private static GateAccess RulesAccess(GateRoute route, PathString path)
    {
        var fallback = AppAccess(route, path);
        if (route.PathRules.Count == 0)
        {
            return fallback;
        }

        if (Segments(path.HasValue ? path.Value! : "/") is not { } segments)
        {
            return route.PathRules.Aggregate(fallback, (access, rule) => access.And(RuleAccess(route, rule, fallback)));
        }

        var exact = Longest(route.PathRules, segments, StringComparison.Ordinal);
        var anyCase = Longest(route.PathRules, segments, StringComparison.OrdinalIgnoreCase);
        var access = exact is null ? fallback : RuleAccess(route, exact, fallback);
        return ReferenceEquals(exact, anyCase) || anyCase is null ? access : access.And(RuleAccess(route, anyCase, fallback));
    }

    /// <summary>The app's mode alone, as if it had no path rules.</summary>
    public static GateAccess AppAccess(GateRoute route, PathString path)
    {
        var signIn = new GateAccess(GateNeed.SignIn, false, route.MinGroupId, true);
        return route.Mode switch
        {
            GateMode.Lan => signIn with { Need = GateNeed.SignInUnlessLan },
            GateMode.Paths => GateRules.IsProtectedPath(path, route.PathPrefixes) ? signIn : signIn with { Need = GateNeed.Open },
            GateMode.LanOnly => signIn with { Need = GateNeed.Open, LanOnly = true },
            GateMode.Open => signIn with { Need = GateNeed.Open },
            _ => signIn,
        };
    }

    private static GateAccess RuleAccess(GateRoute route, GateRouteRule rule, GateAccess fallback)
    {
        var open = new GateAccess(GateNeed.Open, false, route.MinGroupId, true);
        return rule.Access switch
        {
            GatePathAccess.Public => open,
            GatePathAccess.SignIn => new GateAccess(GateNeed.SignIn, false, rule.MinGroupId ?? route.MinGroupId, rule.MinGroupId is null),
            GatePathAccess.LanOnly => open with { LanOnly = true },
            _ => fallback,
        };
    }

    // Rules are kept longest first (GateConfig), so the first one that matches is the longest.
    private static GateRouteRule? Longest(IReadOnlyList<GateRouteRule> rules, string[] segments, StringComparison comparison) =>
        rules.FirstOrDefault(rule => rule.Segments.Length <= segments.Length &&
                                     rule.Segments.Select((segment, i) => string.Equals(segment, segments[i], comparison)).All(same => same));

    /// <summary>
    /// The path's segments with <c>.</c> and <c>..</c> resolved, or null when backends could read it in more than one way:
    /// a <c>%</c> left after decoding (an encoded slash or backslash, or a double encoding), a backslash, a <c>;</c>
    /// parameter, an empty segment (<c>//</c>), a segment ending in a dot or a space, or a control character.
    /// </summary>
    internal static string[]? Segments(string path)
    {
        if (!path.StartsWith('/') || path.AsSpan().IndexOfAny("%\\;") >= 0 || path.Any(char.IsControl))
        {
            return null;
        }

        var parts = path[1..].Split('/');
        var segments = new List<string>(parts.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            switch (part)
            {
                case "" when i == parts.Length - 1:
                case ".":
                    break;
                case "":
                    return null;
                case "..":
                    if (segments.Count > 0)
                    {
                        segments.RemoveAt(segments.Count - 1);
                    }

                    break;
                default:
                    if (part.EndsWith('.') || part.EndsWith(' '))
                    {
                        return null;
                    }

                    segments.Add(part);
                    break;
            }
        }

        return [.. segments];
    }

    /// <summary>
    /// The rules an admin entered, checked and tidied: prefixes start with <c>/</c>, lose a trailing slash and are typed
    /// decoded (no <c>%</c> escapes, backslashes, <c>;</c>, <c>?</c>, <c>#</c>, empty, <c>.</c> or <c>..</c> segments);
    /// no prefix twice (ignoring case); groups 0 to 998. Returns the first problem in words.
    /// </summary>
    public static (List<GatePathRule> Rules, string? Error) Parse(IEnumerable<GatePathRule>? rules)
    {
        var result = new List<GatePathRule>();
        foreach (var rule in rules ?? [])
        {
            var prefix = (rule.Prefix ?? string.Empty).Trim();
            prefix = prefix.Length > 1 ? prefix.TrimEnd('/') : prefix;
            if (PrefixError(prefix) is { } error)
            {
                return (result, error);
            }

            if (!Enum.IsDefined(rule.Access))
            {
                return (result, $"Pick what {prefix} needs.");
            }

            if (rule.MinGroupId is < GroupLevels.Admin or > GroupLevels.AnySignedIn)
            {
                return (result, $"The group for {prefix} must be 0 to 998 (998 is anyone signed in).");
            }

            if (result.Any(r => string.Equals(r.Prefix, prefix, StringComparison.OrdinalIgnoreCase)))
            {
                return (result, $"{prefix} has more than one rule.");
            }

            result.Add(new GatePathRule { Prefix = prefix, Access = rule.Access, MinGroupId = rule.Access == GatePathAccess.SignIn ? rule.MinGroupId : null });
        }

        return result.Count > MaxRules ? (result, $"An app has at most {MaxRules} path rules.") : (result, null);
    }

    /// <summary>Why <paramref name="prefix"/> can't be a rule's prefix, or null when it can (see <see cref="Parse"/>).</summary>
    public static string? PrefixError(string? prefix)
    {
        prefix = (prefix ?? string.Empty).Trim();
        prefix = prefix.Length > 1 ? prefix.TrimEnd('/') : prefix;
        if (prefix.Length == 0)
        {
            return "Enter a path, such as /admin.";
        }

        if (!prefix.StartsWith('/'))
        {
            return $"{prefix} must start with /.";
        }

        if (prefix == "/")
        {
            return "A rule for / would cover the whole app; pick the app's mode instead.";
        }

        if (prefix.Length > MaxPrefixLength)
        {
            return $"{prefix[..20]}... is longer than {MaxPrefixLength} characters.";
        }

        if (prefix.AsSpan().IndexOfAny("%\\;?#") >= 0 || prefix.Any(char.IsControl))
        {
            return $"{prefix}: type the path as people see it, without %-escapes, backslashes, ;, ? or #.";
        }

        return Segments(prefix) is { } segments && segments.Length == prefix.Count(c => c == '/')
            ? null
            : $"{prefix}: no empty, . or .. parts, and no part ending in a dot or a space.";
    }

    /// <summary>The rules as the gate matches them, longest prefix first.</summary>
    public static IReadOnlyList<GateRouteRule> Compile(IEnumerable<GatePathRule> rules) =>
    [
        .. rules
            .Where(rule => PrefixError(rule.Prefix) is null)
            .Select(rule => new GateRouteRule(rule.Prefix, Segments(rule.Prefix)!, rule.Access, rule.MinGroupId))
            .OrderByDescending(rule => rule.Segments.Length),
    ];

    /// <summary>A short description of a rule for the admin page and the import preview.</summary>
    public static string Describe(GatePathAccess access, int? minGroupId) => access switch
    {
        GatePathAccess.Public => "public",
        GatePathAccess.SignIn => minGroupId is { } group ? $"sign-in, group {group} or lower, even on the LAN" : "sign-in, even on the LAN",
        GatePathAccess.LanOnly => "LAN only",
        _ => "same as the app",
    };
}
