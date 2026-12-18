using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>
/// Compares HomePort's answer with a baseline's: status, content type, envelope <c>result</c>/<c>message</c>, JSON shape
/// (property names and value kinds, not volatile values), chosen values and headers, and cookie names and attributes.
/// Returns the differences that no divergence explains; empty means "same".
/// </summary>
public static class ParityComparer
{
    /// <summary>Cookie lifetimes are compared to the minute; requests are a few seconds apart.</summary>
    private static readonly TimeSpan LifetimeTolerance = TimeSpan.FromMinutes(5);

    public static IReadOnlyList<string> Compare(ResponseSnapshot baseline, ResponseSnapshot homePort, ParityRules rules)
    {
        var divergences = rules.Divergences.Concat(KnownDivergences.Always).ToList();
        var differences = new List<string>();

        // Never allowed, whatever the baseline sends and whatever divergence applies (auth-and-sso.md §9.2).
        FindSecrets(homePort.Json, "$", differences);

        // Organizr's PHP error dump carries file paths and stack details; only the baseline may send it (api/index.md).
        if (homePort.Node("response.exceptions") is not null)
        {
            differences.Add("$.response.exceptions: HomePort must never send this member (api/index.md, Response envelope)");
        }

        if (divergences.Any(d => d.HomePortStatuses.Contains(homePort.Status)))
        {
            // A documented answer of HomePort's own (even when the baseline happens to use the same status): its body
            // follows HomePort's rules, so only cookies are still compared.
            CompareCookies(baseline, homePort, divergences, differences);
            return differences;
        }

        if (baseline.Status != homePort.Status)
        {
            differences.Add($"status: {baseline.Status} vs {homePort.Status}");
        }

        if (baseline.MediaType is not null && baseline.MediaType != homePort.MediaType)
        {
            differences.Add($"content type: {baseline.MediaType} vs {homePort.MediaType ?? "(no body)"}");
        }

        if (baseline.Json is not null)
        {
            CompareJson(baseline, homePort, rules, divergences, differences);
        }

        foreach (var header in rules.SameHeaders)
        {
            if (baseline.Header(header) != homePort.Header(header))
            {
                differences.Add($"header {header}: '{baseline.Header(header) ?? "(missing)"}' vs '{homePort.Header(header) ?? "(missing)"}'");
            }
        }

        CompareCookies(baseline, homePort, divergences, differences);
        return differences;
    }

    private static void CompareJson(ResponseSnapshot baseline, ResponseSnapshot homePort, ParityRules rules, List<Divergence> divergences, List<string> differences)
    {
        if (homePort.Json is null)
        {
            differences.Add("body: baseline answered JSON, HomePort didn't");
            return;
        }

        if (baseline.Value("response.result") != homePort.Value("response.result"))
        {
            differences.Add($"response.result: '{baseline.Value("response.result")}' vs '{homePort.Value("response.result")}'");
        }

        if (rules.CompareMessage && baseline.Value("response.message") != homePort.Value("response.message"))
        {
            differences.Add($"response.message: '{baseline.Value("response.message")}' vs '{homePort.Value("response.message")}'");
        }

        CompareShape(baseline.Json, homePort.Json, "$", divergences, differences);

        foreach (var path in rules.SameValues)
        {
            if (!SameValue(baseline.Node(path), homePort.Node(path)))
            {
                differences.Add($"{path}: {baseline.Node(path)?.ToJsonString() ?? "(missing)"} vs {homePort.Node(path)?.ToJsonString() ?? "(missing)"}");
            }
        }
    }

    /// <summary>
    /// Same property names and value kinds. JSON null matches anything (volatile and nullable values). Arrays compare
    /// their first elements when both have one; an array empty on only one side is a difference. Values of the same JSON
    /// kind always match; across kinds, numbers, numeric strings and booleans are compatible, because Organizr returns 0/1
    /// columns as stored (api/tabs.md, "Value encoding notes"). Divergences may ignore fields or the values at paths, let a
    /// path be missing from either side (<see cref="Divergence.OptionalPaths"/>), or let HomePort leave out members of an
    /// object (<see cref="Divergence.SubsetPaths"/>).
    /// </summary>
    internal static void CompareShape(JsonNode? baseline, JsonNode? homePort, string path, IReadOnlyList<Divergence> divergences, List<string> differences)
    {
        if (baseline is null || homePort is null || divergences.Any(d => d.IgnoredPaths.Contains(path)))
        {
            return;
        }

        var (baselineKind, homePortKind) = (KindOf(baseline), KindOf(homePort));
        if (baselineKind != homePortKind && !(IsNumberLike(baseline) && IsNumberLike(homePort)))
        {
            differences.Add($"{path}: {baselineKind} vs {homePortKind}");
            return;
        }

        if (baseline is JsonObject baselineObject && homePort is JsonObject homePortObject)
        {
            var ignored = divergences.SelectMany(d => d.IgnoredFields).ToHashSet(StringComparer.Ordinal);
            var subset = divergences.Any(d => d.SubsetPaths.Contains(path));
            foreach (var (name, value) in baselineObject)
            {
                if (ignored.Contains(name))
                {
                    continue;
                }

                if (!homePortObject.ContainsKey(name))
                {
                    if (!subset && !IsOptionalPath(divergences, $"{path}.{name}"))
                    {
                        differences.Add($"{path}.{name}: missing in HomePort");
                    }

                    continue;
                }

                CompareShape(value, homePortObject[name], $"{path}.{name}", divergences, differences);
            }

            foreach (var (name, _) in homePortObject)
            {
                if (!ignored.Contains(name) && !IsOptionalPath(divergences, $"{path}.{name}") && !baselineObject.ContainsKey(name))
                {
                    differences.Add($"{path}.{name}: only in HomePort");
                }
            }
        }
        else if (baseline is JsonArray baselineArray && homePort is JsonArray homePortArray)
        {
            if (baselineArray.Count > 0 && homePortArray.Count == 0)
            {
                differences.Add($"{path}: empty in HomePort");
            }
            else if (baselineArray.Count == 0 && homePortArray.Count > 0)
            {
                differences.Add($"{path}: empty in baseline");
            }
            else if (baselineArray.Count > 0)
            {
                CompareShape(baselineArray[0], homePortArray[0], $"{path}[0]", divergences, differences);
            }
        }
    }

    private static bool IsOptionalPath(IReadOnlyList<Divergence> divergences, string path) => divergences.Any(d => d.OptionalPaths.Contains(path));

    internal static bool SameValue(JsonNode? baseline, JsonNode? homePort) =>
        JsonNode.DeepEquals(baseline, homePort) || (Scalar(baseline) is { } a && a == Scalar(homePort));

    /// <summary>Reports every secret field or password-hash-looking value HomePort put anywhere in its body.</summary>
    internal static void FindSecrets(JsonNode? node, string path, List<string> differences)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    if (KnownDivergences.SecretFields.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        differences.Add($"{path}.{name}: HomePort must never return this field (auth-and-sso.md §9.2)");
                    }
                    else
                    {
                        FindSecrets(value, $"{path}.{name}", differences);
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    FindSecrets(array[i], $"{path}[{i}]", differences);
                }

                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String
                && KnownDivergences.SecretValuePrefixes.Any(p => value.GetValue<string>().StartsWith(p, StringComparison.Ordinal)):
                differences.Add($"{path}: HomePort returned what looks like a password hash or 2FA secret (auth-and-sso.md §9.2)");
                break;
            default:
                break;
        }
    }

    private static string KindOf(JsonNode node) => node.GetValueKind() switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "number",
    };

    private static bool IsNumberLike(JsonNode node) => node.GetValueKind() switch
    {
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => true,
        JsonValueKind.String => double.TryParse(node.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out _),
        _ => false,
    };

    // 1, "1" and true are the same value; so are 0, "0" and false.
    private static string? Scalar(JsonNode? node) => node is JsonValue value ? value.GetValueKind() switch
    {
        JsonValueKind.True => "1",
        JsonValueKind.False => "0",
        JsonValueKind.String => value.GetValue<string>(),
        JsonValueKind.Number => value.ToJsonString(),
        _ => null,
    } : null;

    private static void CompareCookies(ResponseSnapshot baseline, ResponseSnapshot homePort, List<Divergence> divergences, List<string> differences)
    {
        var ignored = divergences.SelectMany(d => d.IgnoredCookies).ToList();
        var stricter = divergences.SelectMany(d => d.StricterCookies).ToList();
        var anyDomain = divergences.SelectMany(d => d.AnyDomainCookies).ToList();
        var baselineCookies = Shapes(baseline, ignored, anyDomain);
        var homePortCookies = Shapes(homePort, ignored, anyDomain);

        foreach (var name in baselineCookies.Keys.Union(homePortCookies.Keys).Order(StringComparer.Ordinal))
        {
            var allowStricter = Divergence.Matches(stricter, name);
            var expected = baselineCookies.GetValueOrDefault(name) ?? [];
            var actual = homePortCookies.GetValueOrDefault(name) ?? [];
            foreach (var cookie in expected.Where(e => !actual.Any(a => Matches(e, a, allowStricter))))
            {
                differences.Add($"cookie {name}: baseline sent {cookie}, HomePort didn't");
            }

            foreach (var cookie in actual.Where(a => !expected.Any(e => Matches(e, a, allowStricter))))
            {
                differences.Add($"cookie {name}: HomePort sent {cookie}, baseline didn't");
            }
        }
    }

    /// <summary>
    /// Distinct cookie variants per name. Organizr sends each cookie twice (parent domain and host); on a host without a
    /// parent domain both are the same, so only distinct variants count. Cookies in <paramref name="anyDomain"/> lose
    /// their domain first, so the pair collapses into one.
    /// </summary>
    private static Dictionary<string, List<CookieShape>> Shapes(ResponseSnapshot snapshot, List<string> ignored, List<string> anyDomain) =>
        snapshot.Cookies
            .Where(c => !Divergence.Matches(ignored, c.Name))
            .GroupBy(c => c.Name, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(c => CookieShape.From(c, snapshot)).Select(s => Divergence.Matches(anyDomain, g.Key) ? s with { Domain = "<any>" } : s).Distinct().ToList(),
                StringComparer.Ordinal);

    private static bool Matches(CookieShape baseline, CookieShape homePort, bool allowStricter) =>
        baseline.Deleted == homePort.Deleted
        && baseline.Domain == homePort.Domain
        && baseline.Path == homePort.Path
        // Deleting removes the cookie whatever its flags, so HttpOnly and SameSite only matter on cookies being set.
        // Secure still counts: a browser drops a Secure deletion that arrives over plain HTTP.
        && (baseline.Deleted || baseline.HttpOnly == homePort.HttpOnly || (allowStricter && homePort.HttpOnly))
        && (baseline.Secure == homePort.Secure || (allowStricter && homePort.Secure))
        && (baseline.Deleted || baseline.SameSite == homePort.SameSite || (allowStricter && baseline.SameSite is null && homePort.SameSite is "lax" or "strict"))
        && (baseline.Deleted || SameLifetime(baseline.LifetimeMinutes, homePort.LifetimeMinutes));

    private static bool SameLifetime(int? baseline, int? homePort) =>
        baseline is null ? homePort is null : homePort is not null && Math.Abs(baseline.Value - homePort.Value) <= LifetimeTolerance.TotalMinutes;

    private sealed record CookieShape(bool Deleted, string? Domain, string Path, bool HttpOnly, bool Secure, string? SameSite, int? LifetimeMinutes)
    {
        public static CookieShape From(SetCookie cookie, ResponseSnapshot snapshot)
        {
            var deleted = cookie.IsDeletion(snapshot.Date);
            // The two sides run on different hosts (127.0.0.1:port, localhost); a host-only domain names "the request host".
            var domain = cookie.Domain is { } d && d.TrimStart('.').Equals(HostWithoutPort(snapshot.RequestHost), StringComparison.OrdinalIgnoreCase) ? "<request host>" : cookie.Domain;
            var lifetime = deleted ? null : cookie.Lifetime(snapshot.Date) is { } span ? (int?)Math.Round(span.TotalMinutes) : null;
            return new CookieShape(deleted, domain, cookie.Path, cookie.HttpOnly, cookie.Secure, cookie.SameSite, lifetime);
        }

        public override string ToString() =>
            Deleted
                ? $"a deletion (domain={Domain ?? "none"}, path={Path})"
                : $"(domain={Domain ?? "none"}, path={Path}, httponly={HttpOnly}, secure={Secure}, samesite={SameSite ?? "none"}, lifetime={(LifetimeMinutes is { } m ? $"{m} min" : "session")})";

        private static string HostWithoutPort(string host) => host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? host[..host.LastIndexOf(':')] : host;
    }
}
