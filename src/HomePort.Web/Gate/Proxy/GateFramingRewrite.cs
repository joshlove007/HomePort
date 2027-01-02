using HomePort.Data;
using HomePort.Web.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace HomePort.Web.Gate.Proxy;

/// <summary>What <see cref="GateFramingRewrite.Apply"/> did to a response.</summary>
internal enum FramingOutcome
{
    Unchanged,
    Rewritten,

    /// <summary>A <c>Content-Security-Policy</c> it couldn't read: kept as it was (with <see cref="GateFraming.OnlyHomePort"/>, a narrowing policy is added next to it).</summary>
    Unreadable,
}

/// <summary>
/// "Showing inside HomePort" (docs/gate.md): rewrites a gated app's framing headers so HomePort's origin may show it in an
/// iframe tab. Only <c>frame-ancestors</c> changes; the app's other directives, nonces and <c>X-Frame-Options</c> stay
/// (browsers ignore <c>X-Frame-Options</c> once an enforced <c>frame-ancestors</c> is present, older ones fail closed).
/// The result depends on the response and the app's settings only, never on request headers, so caches can't mix variants.
/// </summary>
internal static class GateFramingRewrite
{
    public const string ReportOnlyHeader = "Content-Security-Policy-Report-Only";
    private const string Ancestors = "frame-ancestors";
    private const string Self = "'self'";
    private static readonly char[] Spaces = [' ', '\t'];

    /// <summary>
    /// Rewrites <paramref name="headers"/> for <paramref name="framing"/>: <c>frame-ancestors</c> becomes
    /// <c>['self'] P E... S...</c> in the first enforced policy (P <paramref name="portalOrigin"/>, E
    /// <paramref name="extraOrigins"/>, S the sources every enforced <c>frame-ancestors</c> already listed), and is
    /// removed from the other policies and from <c>Content-Security-Policy-Report-Only</c>.
    /// <paramref name="mayAddPolicy"/> is false for answers whose headers a browser merges over a stored response
    /// (<c>304</c>, <c>206</c>): a new <c>Content-Security-Policy</c> there would replace the stored page's whole policy,
    /// so only fields the answer already carries are rewritten.
    /// </summary>
    public static FramingOutcome Apply(IHeaderDictionary headers, GateFraming framing, string portalOrigin, IReadOnlyList<string> extraOrigins, bool mayAddPolicy = true)
    {
        if (framing == GateFraming.AppDecides)
        {
            return FramingOutcome.Unchanged;
        }

        // Several or unknown X-Frame-Options values (ALLOW-FROM too) count as DENY.
        var frameOptions = FrameOptions(headers);
        var frameOptionsAllowSelf = frameOptions.Count == 0 || frameOptions is [var only] && only.Equals("SAMEORIGIN", StringComparison.OrdinalIgnoreCase);
        var parsed = Parse(headers.ContentSecurityPolicy);
        if (framing == GateFraming.AppOrHomePort)
        {
            // Browsers skip an X-Frame-Options they don't know, so only these two say anything.
            if (parsed?.SelectMany(policies => policies).Any(policy => FirstAncestors(policy) is not null) == true ||
                frameOptions.Any(value => value.Equals("DENY", StringComparison.OrdinalIgnoreCase) || value.Equals("SAMEORIGIN", StringComparison.OrdinalIgnoreCase)))
            {
                return FramingOutcome.Unchanged;
            }

            framing = GateFraming.OnlyHomePort;
        }

        if (parsed is not { } fields)
        {
            // "Only HomePort" must not leave an unreadable app open to every site. Another policy can only tighten what the
            // app's own (kept as they are) allow, so add one with just frame-ancestors. Fields are present, so this never
            // gives a 304 a policy it didn't carry.
            if (framing == GateFraming.OnlyHomePort)
            {
                string[] allowed = [.. frameOptionsAllowSelf ? [Self] : Array.Empty<string>(), portalOrigin, .. extraOrigins];
                headers.ContentSecurityPolicy = StringValues.Concat(headers.ContentSecurityPolicy, $"{Ancestors} {string.Join(' ', allowed.Distinct(StringComparer.OrdinalIgnoreCase))}");
            }

            return FramingOutcome.Unreadable;
        }

        if (fields.Count == 0 && !mayAddPolicy)
        {
            return StripReportOnly(headers) ? FramingOutcome.Rewritten : FramingOutcome.Unchanged;
        }

        // Browsers ignore X-Frame-Options as soon as one enforced policy has frame-ancestors, so it only counts without one.
        var lists = fields.SelectMany(policies => policies).Select(FirstAncestors).OfType<string[]>().ToList();
        var restricts = lists.Count > 0 ? lists.Any(sources => !sources.Contains("*")) : frameOptions.Count > 0;
        if (!restricts && framing == GateFraming.AllowHomePort)
        {
            return StripReportOnly(headers) ? FramingOutcome.Rewritten : FramingOutcome.Unchanged;
        }

        // '*' also allows the app's own origin.
        var selfAllowed = lists.Count > 0
            ? lists.All(sources => sources.Any(source => source == "*" || source.Equals(Self, StringComparison.OrdinalIgnoreCase)))
            : frameOptionsAllowSelf;
        // Sources the app allowed in every enforced policy (a policy that leaves one out already refused it).
        var listed = lists.Count == 0
            ? []
            : lists.Select(ExplicitSources).Aggregate((kept, next) => [.. kept.Intersect(next, StringComparer.OrdinalIgnoreCase)]);
        string[] sources = [.. selfAllowed ? [Self] : Array.Empty<string>(), portalOrigin, .. extraOrigins, .. listed];
        var directive = new Directive(Ancestors, $"{Ancestors} {string.Join(' ', sources.Distinct(StringComparer.OrdinalIgnoreCase))}", []);

        foreach (var policy in fields.SelectMany(policies => policies))
        {
            policy.RemoveAll(IsAncestors);
        }

        if (fields.Count == 0)
        {
            headers.ContentSecurityPolicy = directive.Text;
        }
        else
        {
            fields[0][0].Add(directive);
            headers.ContentSecurityPolicy = Serialize(fields);
        }

        StripReportOnly(headers);
        return FramingOutcome.Rewritten;
    }

    /// <summary>Removes <c>frame-ancestors</c> from a readable <c>Content-Security-Policy-Report-Only</c>; true when it did.</summary>
    private static bool StripReportOnly(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue(ReportOnlyHeader, out var reportOnly) || Parse(reportOnly) is not { } reports ||
            reports.SelectMany(policies => policies).Sum(policy => policy.RemoveAll(IsAncestors)) == 0)
        {
            return false;
        }

        var kept = Serialize(reports);
        if (kept.Count == 0)
        {
            headers.Remove(ReportOnlyHeader);
        }
        else
        {
            headers[ReportOnlyHeader] = kept;
        }

        return true;
    }

    /// <summary>
    /// Turns <c>Location: http://&lt;host&gt;[:80]/...</c> into <paramref name="origin"/>, the app's own https one
    /// (<see cref="GateHandshake.AppOrigin"/>), also when it names that one's port; any other location is left alone.
    /// Only call it for https requests: an http redirect inside an https frame is blocked as mixed content.
    /// </summary>
    public static bool FixHttpRedirect(IHeaderDictionary headers, string host, string origin)
    {
        if (headers.Location is not [{ } location] || !location.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // An IPv6 address, of a path app, is in brackets in an address.
        host = host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;
        var rest = location["http://".Length..];
        // An http origin is HomePort's address at home, and this request came over https all the same.
        var app = origin.StartsWith("https://", StringComparison.Ordinal) ? origin : "https://" + host;
        var end = rest.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? rest : rest[..end];
        if (!authority.Equals(host, StringComparison.OrdinalIgnoreCase) && !authority.Equals(host + ":80", StringComparison.OrdinalIgnoreCase) &&
            !authority.Equals(app["https://".Length..], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        headers.Location = app + (end < 0 ? "/" : rest[end..]);
        return true;
    }

    /// <summary>
    /// Whether these (final) headers let <paramref name="origin"/> frame the page: true, false, or null when the policy
    /// can't be read. <paramref name="pageScheme"/> is the gated page's own scheme, which a source without one inherits.
    /// Used for the portal's "refuses framing" hint, so a doubtful source counts as not matching.
    /// </summary>
    public static bool? Allows(IHeaderDictionary headers, string origin, string pageScheme, string? appOrigin = null)
    {
        if (Parse(headers.ContentSecurityPolicy) is not { } fields || !Uri.TryCreate(origin, UriKind.Absolute, out var target))
        {
            return null;
        }

        var lists = fields.SelectMany(policies => policies).Select(FirstAncestors).OfType<string[]>().ToList();
        if (lists.Count > 0)
        {
            return lists.All(sources => sources.Any(source => Matches(source, target, pageScheme, appOrigin)));
        }

        return !FrameOptions(headers).Any(value =>
            value.Equals("DENY", StringComparison.OrdinalIgnoreCase) ||
            (value.Equals("SAMEORIGIN", StringComparison.OrdinalIgnoreCase) && !SameOrigin(origin, appOrigin)));
    }

    internal static bool SameOrigin(string? left, string? right) =>
        Uri.TryCreate(left, UriKind.Absolute, out var a) && Uri.TryCreate(right, UriKind.Absolute, out var b) &&
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.HostName(), b.HostName(), StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    /// <summary>
    /// The origin of <paramref name="url"/> as a CSP source: scheme, host in punycode (an IPv6 address keeps its
    /// brackets) and a non-default port. Null for anything but an absolute http(s) URL.
    /// </summary>
    public static string? Origin(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var host = url.HostNameType == UriHostNameType.IPv6 ? $"[{url.HostName().Trim('[', ']')}]" : url.HostName();
        return NormalizeOrigin(url.IsDefaultPort ? $"{url.Scheme}://{host}" : $"{url.Scheme}://{host}:{url.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// An extra origin an admin typed, as <see cref="SecurityHeaders.NormalizeOrigin"/> accepts it (a bare http(s) origin,
    /// no path or user info), or null.
    /// </summary>
    public static string? NormalizeOrigin(string? value)
    {
        try
        {
            var origin = SecurityHeaders.NormalizeOrigin(value ?? string.Empty);
            // Uri accepts a few host characters a CSP source can't hold; nothing else may end up in the header.
            return origin.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '/' or '[' or ']') ? origin : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// One line for the admin page about what the app sends, such as <c>Sends X-Frame-Options: SAMEORIGIN</c>.
    /// </summary>
    public static string Describe(GateFramingHeaders seen)
    {
        if (Parse(new StringValues(seen.Policies)) is not { } fields)
        {
            return "Sends a Content-Security-Policy HomePort can't read, so the gate keeps it exactly as it is.";
        }

        var parts = new List<string>();
        if (seen.FrameOptions.Length > 0)
        {
            parts.Add($"X-Frame-Options: {string.Join(", ", seen.FrameOptions)}");
        }

        parts.AddRange(fields.SelectMany(policies => policies).Select(FirstAncestors).OfType<string[]>()
            .Select(sources => $"Content-Security-Policy {Ancestors} {(sources.Length == 0 ? "'none'" : string.Join(' ', sources))}"));
        return parts.Count == 0 ? "Sends no framing headers: any site may show it." : $"Sends {string.Join(" and ", parts)}";
    }

    /// <summary>
    /// The <c>frame-ancestors</c> the gate would send for <paramref name="seen"/> with these settings, or null when it would
    /// change nothing. <see cref="FramingPreview.SeparatePolicy"/> when it goes into a policy of its own next to the
    /// app's unreadable one (<see cref="GateFraming.OnlyHomePort"/>).
    /// </summary>
    public static FramingPreview? Preview(GateFramingHeaders seen, GateFraming framing, string portalOrigin, IReadOnlyList<string> extraOrigins)
    {
        IHeaderDictionary headers = new HeaderDictionary();
        if (seen.FrameOptions.Length > 0)
        {
            headers.XFrameOptions = seen.FrameOptions;
        }

        if (seen.Policies.Length > 0)
        {
            headers.ContentSecurityPolicy = seen.Policies;
        }

        var before = headers.ContentSecurityPolicy.Count;
        return Apply(headers, framing, portalOrigin, extraOrigins) switch
        {
            FramingOutcome.Rewritten when Parse(headers.ContentSecurityPolicy) is { } fields =>
                new FramingPreview(fields.SelectMany(policies => policies).SelectMany(policy => policy).First(IsAncestors).Text, SeparatePolicy: false),
            FramingOutcome.Unreadable when headers.ContentSecurityPolicy.Count > before =>
                new FramingPreview(headers.ContentSecurityPolicy[^1]!, SeparatePolicy: true),
            _ => null,
        };
    }

    private sealed record Directive(string Name, string Text, string[] Sources);

    /// <summary>
    /// Header fields, each a list of policies (split on <c>,</c>), each a list of directives (split on <c>;</c>). Null
    /// when a directive name isn't <c>[A-Za-z0-9-]+</c> or a field holds control characters.
    /// </summary>
    private static List<List<List<Directive>>>? Parse(StringValues values)
    {
        var fields = new List<List<List<Directive>>>();
        foreach (var value in values)
        {
            var field = value ?? string.Empty;
            if (field.Any(c => (c < ' ' && c != '\t') || c == '\x7f'))
            {
                return null;
            }

            var policies = new List<List<Directive>>();
            foreach (var policy in field.Split(','))
            {
                var directives = new List<Directive>();
                foreach (var part in policy.Split(';'))
                {
                    var tokens = part.Split(Spaces, StringSplitOptions.RemoveEmptyEntries);
                    if (tokens.Length == 0)
                    {
                        continue;
                    }

                    if (!tokens[0].All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                    {
                        return null;
                    }

                    directives.Add(new Directive(tokens[0], part.Trim(Spaces), tokens[1..]));
                }

                policies.Add(directives);
            }

            fields.Add(policies);
        }

        return fields;
    }

    private static StringValues Serialize(List<List<List<Directive>>> fields) =>
        new([.. fields
            .Select(policies => string.Join(", ", policies.Where(policy => policy.Count > 0).Select(policy => string.Join("; ", policy.Select(d => d.Text)))))
            .Where(field => field.Length > 0)]);

    private static bool IsAncestors(Directive directive) => directive.Name.Equals(Ancestors, StringComparison.OrdinalIgnoreCase);

    /// <summary>A policy's <c>frame-ancestors</c> sources (only the first such directive counts), or null without one.</summary>
    private static string[]? FirstAncestors(List<Directive> policy) => policy.FirstOrDefault(IsAncestors)?.Sources;

    private static List<string> FrameOptions(IHeaderDictionary headers) =>
        [.. headers.XFrameOptions.SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))];

    /// <summary>Host sources: not <c>'none'</c>, <c>'self'</c> or another keyword, not <c>*</c>, not scheme-only like <c>https:</c>.</summary>
    private static IEnumerable<string> ExplicitSources(string[] sources) =>
        sources.Where(source => source != "*" && !source.StartsWith('\'') && !IsSchemeOnly(source));

    private static bool IsSchemeOnly(string source) =>
        source.Length > 1 && source[^1] == ':' && char.IsAsciiLetter(source[0]) &&
        source[..^1].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.');

    /// <summary>
    /// CSP source matching, enough for a hint: <c>*</c>, scheme-only, and host sources with <c>*</c> or <c>*.</c> hosts and
    /// ports. A host source without a scheme takes <paramref name="pageScheme"/>'s (an http page's also allows https).
    /// </summary>
    private static bool Matches(string source, Uri target, string pageScheme, string? appOrigin)
    {
        if (source == "*")
        {
            return true;
        }

        if (IsSchemeOnly(source))
        {
            return SchemeMatches(source[..^1], target.Scheme);
        }

        if (source.Equals(Self, StringComparison.OrdinalIgnoreCase))
        {
            return SameOrigin(target.GetLeftPart(UriPartial.Authority), appOrigin);
        }

        if (source.StartsWith('\''))
        {
            return false;
        }

        var rest = source;
        var scheme = pageScheme;
        if (rest.IndexOf("://", StringComparison.Ordinal) is var separator and > 0)
        {
            scheme = rest[..separator];
            rest = rest[(separator + 3)..];
        }

        if (rest.IndexOf('/') is var slash and >= 0)
        {
            rest = rest[..slash];
        }

        var host = rest;
        string? port = null;
        if (rest.LastIndexOf(':') is var colon and >= 0 && !rest.EndsWith(']'))
        {
            host = rest[..colon];
            port = rest[(colon + 1)..];
        }

        var hostMatches = host == "*" ||
                          (host.StartsWith("*.", StringComparison.Ordinal)
                              ? target.HostName().EndsWith(host[1..], StringComparison.OrdinalIgnoreCase)
                              : target.HostName().Equals(host, StringComparison.OrdinalIgnoreCase));
        var portMatches = port switch
        {
            null => target.IsDefaultPort,
            "*" => true,
            _ => int.TryParse(port, out var number) && number == target.Port,
        };
        return SchemeMatches(scheme, target.Scheme) && hostMatches && portMatches;
    }

    private static bool SchemeMatches(string scheme, string target) =>
        scheme.Equals(target, StringComparison.OrdinalIgnoreCase) || (scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && target == "https");
}

/// <summary>The framing headers the health check saw on an app's start page.</summary>
internal sealed record GateFramingHeaders(string[] FrameOptions, string[] Policies);

/// <summary>What the admin page shows the gate would send: the <c>frame-ancestors</c> directive, and whether it is a policy of its own.</summary>
internal sealed record FramingPreview(string Directive, bool SeparatePolicy);
