using System.Globalization;
using System.Text.RegularExpressions;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Transforms;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// A <see cref="GateHeaderRule"/> as the gate applies it, with a secret value already read. A class without a
/// <c>ToString</c> on purpose: a record's would write the value wherever the route is logged.
/// </summary>
internal sealed class GateRouteHeader(GateHeaderDirection direction, GateHeaderAction action, string name, string? value, bool secret)
{
    public GateHeaderDirection Direction { get; } = direction;

    public GateHeaderAction Action { get; } = action;

    public string Name { get; } = name;

    /// <summary>The value, placeholders and all; null for <see cref="GateHeaderAction.Remove"/> and for a secret that has no value (yet).</summary>
    public string? Value { get; } = value;

    public bool Secret { get; } = secret;

    /// <summary>
    /// A secret nobody typed yet, one that can't be decrypted any more, or a stored value the gate can't use: the rule sends
    /// nothing. To the app, the browser's own header of that name is taken away all the same.
    /// </summary>
    public bool NeedsValue => Action != GateHeaderAction.Remove && Value is null;
}

/// <summary>
/// An app's header rules (docs/gate.md "Header rules"): headers the gate adds, sets or removes, in order, on requests to
/// the app and on the app's answers to the browser. <see cref="Refusal"/> lists what no rule may touch, because signing
/// in, framing, caching or the connection depend on it; it's checked when a rule is saved and again when the gate loads it.
/// </summary>
internal static partial class GateHeaderRules
{
    public const int MaxRules = 30;
    public const int MaxNameLength = 100;
    public const int MaxValueLength = 4000;

    /// <summary>What a value may name; the gate fills these in. All of them are things the app or the browser can already see.</summary>
    public static readonly IReadOnlyList<string> Placeholders = ["{client-ip}", "{host}", "{scheme}"];

    private const string SecretPrefix = "gate.header.";

    private const string SignIn = "HomePort uses it to sign people in, so a rule can't change it.";
    private const string Forwarded = "HomePort sets it from the real request, so a rule can't change it.";
    private const string Connection = "it belongs to the connection or the body, which the gate passes on as they are.";
    private const string Framing = "use \"Showing the app in a HomePort tab\" instead.";
    private const string Caching = "the gate uses it to keep signed-in pages out of shared caches.";
    private const string CrossSite = "it would let other sites read the app with someone's sign-in.";

    // By whole name; prefixes are below. Names are compared ignoring case.
    private static readonly Dictionary<string, string> Refused = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Host"] = "use \"Send the public host name to the app\" instead.",
        ["Cookie"] = SignIn, ["Cookie2"] = SignIn, ["Set-Cookie"] = SignIn, ["Set-Cookie2"] = SignIn, ["Clear-Site-Data"] = SignIn,
        ["Service-Worker-Allowed"] = "it could let the app's pages take over HomePort's.",
        ["Connection"] = Connection, ["Keep-Alive"] = Connection, ["TE"] = Connection, ["Trailer"] = Connection, ["Transfer-Encoding"] = Connection,
        ["Upgrade"] = Connection, ["HTTP2-Settings"] = Connection, ["Expect"] = Connection, ["Alt-Svc"] = Connection,
        ["Content-Length"] = Connection, ["Content-Encoding"] = Connection, ["Content-Range"] = Connection, ["Content-Type"] = Connection,
        ["Accept-Ranges"] = Connection, ["Range"] = Connection,
        ["X-Frame-Options"] = Framing, ["Content-Security-Policy"] = Framing, ["Content-Security-Policy-Report-Only"] = Framing,
        ["Pragma"] = Caching, ["Expires"] = Caching, ["Vary"] = Caching, ["Age"] = Caching, ["Surrogate-Control"] = Caching,
        ["ETag"] = Caching, ["Last-Modified"] = Caching, ["If-Match"] = Caching, ["If-None-Match"] = Caching, ["If-Modified-Since"] = Caching,
        ["If-Unmodified-Since"] = Caching, ["If-Range"] = Caching,
        ["Location"] = "redirects have their own setting (\"Fix http:// redirects to https\").",
        ["Refresh"] = "it would send people to another page.",
        ["X-Rewrite-URL"] = "some apps read the path from it, past the gate's path rules.",
        ["X-Sendfile"] = "a proxy in front of HomePort would obey it.", ["X-Lighttpd-Send-File"] = "a proxy in front of HomePort would obey it.",
    };

    private static readonly (string Prefix, string Why)[] RefusedPrefixes =
    [
        ("X-Forwarded", Forwarded), ("X-Original-", Forwarded), ("Sec-", "only the browser may say it."), ("Proxy-", Connection),
        ("Access-Control-", CrossSite), ("Dock-", SignIn), ("HomePort-", SignIn), ("X-Accel-", "a proxy in front of HomePort would obey it."),
    ];

    /// <summary>
    /// Why no rule may name <paramref name="name"/> (in either direction), as a sentence, or null when one may. The
    /// identity headers are <see cref="GateTransforms.IsDropped"/>'s, so the two lists can't drift apart.
    /// </summary>
    public static string? Refusal(string name)
    {
        if (name.Length is 0 or > MaxNameLength || !name.All(IsTokenChar))
        {
            return $"A header name is letters, digits and hyphens, at most {MaxNameLength} characters.";
        }

        if (name.Contains('_', StringComparison.Ordinal))
        {
            return $"{name}: header names with an underscore aren't passed on, because many apps read them as the name with a hyphen.";
        }

        var why = Refused.TryGetValue(name, out var reason) ? reason
            : RefusedPrefixes.FirstOrDefault(entry => name.StartsWith(entry.Prefix, StringComparison.OrdinalIgnoreCase)).Why
              ?? (name.EndsWith("Cache-Control", StringComparison.OrdinalIgnoreCase) ? Caching : GateTransforms.IsDropped(name) ? SignIn : null);
        return why is null ? null : $"{name} can't be changed: {why}";
    }

    /// <summary>
    /// Why the gate can't use <paramref name="value"/>, or null. Printable ASCII only: a line break would start another
    /// header, and HTTP clients refuse anything else.
    /// </summary>
    public static string? ValueProblem(string value, bool secret)
    {
        if (value.Length > MaxValueLength)
        {
            return string.Create(CultureInfo.InvariantCulture, $"a value is at most {MaxValueLength} characters.");
        }

        if (value.Any(c => c is < ' ' or > '~'))
        {
            return "a value is plain text on one line: no line breaks, control characters or accented letters.";
        }

        return !secret && Placeholder().Matches(value).Select(match => match.Value).FirstOrDefault(name => !Placeholders.Contains(name)) is { } unknown
            ? $"there's no placeholder {unknown}. Use {string.Join(", ", Placeholders)}."
            : null;
    }

    /// <summary>
    /// Checks rules as someone sends them and turns them into what's stored. A secret's value is null or
    /// <see cref="SecretStore.Masked"/> to keep the one stored for that header (from <paramref name="stored"/>), empty to
    /// clear it, or the new one, which comes back in <c>NewSecrets</c> under the rule's new key and never on the rule. A
    /// new value always gets a new key, so replacing a secret changes the rule. With <paramref name="moved"/> (the app's
    /// address changed) nothing stored is kept: a secret only goes where it was saved for.
    /// </summary>
    public static (List<GateHeaderRule> Rules, Dictionary<string, string> NewSecrets, string? Error) Parse(
        IReadOnlyList<GateHeaderRule> wanted, IReadOnlyList<GateHeaderRule> stored, bool moved)
    {
        if (wanted.Count > MaxRules)
        {
            return Fail(string.Create(CultureInfo.InvariantCulture, $"an app has at most {MaxRules} header rules."));
        }

        var rules = new List<GateHeaderRule>();
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rule in wanted)
        {
            var name = rule.Name?.Trim() ?? string.Empty;
            if (!Enum.IsDefined(rule.Direction) || !Enum.IsDefined(rule.Action))
            {
                return Fail("pick what each rule does.");
            }

            if (Refusal(name) is { } refusal)
            {
                return Fail(refusal);
            }

            var clean = new GateHeaderRule { Direction = rule.Direction, Action = rule.Action, Name = name };
            if (rule.Action == GateHeaderAction.Remove)
            {
                rules.Add(clean);
                continue;
            }

            var value = rule.Value?.Trim(' ');
            if (!rule.Secret)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return Fail($"{name} needs a value. To take the header away, choose Remove.");
                }

                if (SecretStore.IsMasked(value))
                {
                    return Fail($"type {name}'s value: a stored secret can't be turned into a visible one.");
                }

                if (ValueProblem(value, secret: false) is { } problem)
                {
                    return Fail($"{name}: {problem}");
                }

                clean.Value = value;
                rules.Add(clean);
                continue;
            }

            if (rule.Direction == GateHeaderDirection.Response)
            {
                return Fail($"{name}: only a header sent to the app can hold a secret, because the browser sees its own.");
            }

            if (rules.Any(other => other.Secret && SameHeader(other, clean)))
            {
                return Fail($"{name} can have one secret value.");
            }

            clean.Secret = true;
            if (SecretStore.KeepsStored(value))
            {
                clean.SecretKey = stored.FirstOrDefault(other => other.Secret && SameHeader(other, clean))?.SecretKey;
                if (clean.SecretKey is not null && moved)
                {
                    return Fail($"type {name}'s secret value again, or clear it: the app's address or certificate check changed, and a stored secret only goes where it was saved for.");
                }
            }
            else if (value.Length > 0)
            {
                if (ValueProblem(value, secret: true) is { } problem)
                {
                    return Fail($"{name}: {problem}");
                }

                clean.SecretKey = Guid.NewGuid().ToString("N");
                secrets[clean.SecretKey] = value;
            }

            rules.Add(clean);
        }

        return (rules, secrets, null);

        static (List<GateHeaderRule>, Dictionary<string, string>, string?) Fail(string error) => ([], [], error);
    }

    // What the browser is told to be careful about. A frame rule or a content security policy can't be a header rule at all.
    private static readonly HashSet<string> Protections = new(StringComparer.OrdinalIgnoreCase)
    {
        "Strict-Transport-Security", "X-Content-Type-Options", "X-XSS-Protection", "X-Permitted-Cross-Domain-Policies", "X-Download-Options",
        "Referrer-Policy", "Permissions-Policy", "Feature-Policy", "Origin-Agent-Cluster",
        "Cross-Origin-Opener-Policy", "Cross-Origin-Embedder-Policy", "Cross-Origin-Resource-Policy",
    };

    /// <summary>
    /// Whether an Admin confirms it's them for these rules (<see cref="GateAdmin.NeedsProof"/>): one is new, changed or
    /// moved past another for the same header, or one that protected something is gone. They decide what the app is told, what
    /// people's browsers load and where they go.
    /// </summary>
    public static bool NeedsProof(IReadOnlyList<GateHeaderRule> before, IReadOnlyList<GateHeaderRule> after)
    {
        return after.GroupBy(rule => (rule.Direction, rule.Name.ToUpperInvariant())).Any(header => !KeptInOrder(header)) ||
            before.Any(rule => Protects(rule) && !after.Any(kept => Equal(kept, rule)));

        // Whether these are all rules from before, in the order they had.
        bool KeptInOrder(IEnumerable<GateHeaderRule> rules)
        {
            using var old = before.GetEnumerator();
            foreach (var rule in rules)
            {
                do
                {
                    if (!old.MoveNext())
                    {
                        return false;
                    }
                }
                while (!Equal(old.Current, rule));
            }

            return true;
        }

        // Taking a header out of requests keeps the app from getting what a visitor's browser sent.
        static bool Protects(GateHeaderRule rule) => rule.Direction == GateHeaderDirection.Request
            ? rule.Action == GateHeaderAction.Remove
            : rule.Action != GateHeaderAction.Remove && Protections.Contains(rule.Name);

        static bool Equal(GateHeaderRule one, GateHeaderRule other) => Same([one], [other]);
    }

    private static bool SameHeader(GateHeaderRule one, GateHeaderRule other) =>
        one.Direction == other.Direction && string.Equals(one.Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public static bool Same(IReadOnlyList<GateHeaderRule> stored, IReadOnlyList<GateHeaderRule> wanted) =>
        stored.Count == wanted.Count && stored.Zip(wanted).All(pair =>
            pair.First.Direction == pair.Second.Direction && pair.First.Action == pair.Second.Action && pair.First.Name == pair.Second.Name &&
            pair.First.Value == pair.Second.Value && pair.First.Secret == pair.Second.Secret && pair.First.SecretKey == pair.Second.SecretKey);

    /// <summary>
    /// Whether an app that went to <paramref name="before"/> now goes somewhere else, or its certificate is no longer
    /// checked: what makes a stored secret need typing again (docs/development.md "Secrets").
    /// </summary>
    public static bool Moved(string before, bool anyCertificateBefore, string after, bool anyCertificateAfter) =>
        (!anyCertificateBefore && anyCertificateAfter) ||
        !Uri.TryCreate(before, UriKind.Absolute, out var old) || !Uri.TryCreate(after, UriKind.Absolute, out var next) ||
        Uri.Compare(old, next, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) != 0;

    /// <summary>The rules for a form or the API: a stored secret shows as <see cref="SecretStore.Masked"/>, and no key leaves the database.</summary>
    public static List<GateHeaderRule> ForForm(IEnumerable<GateHeaderRule> rules) =>
        [.. rules.Select(rule => new GateHeaderRule
        {
            Direction = rule.Direction, Action = rule.Action, Name = rule.Name, Secret = rule.Secret,
            Value = !rule.Secret ? rule.Value : rule.SecretKey is null ? null : SecretStore.Masked,
        })];

    /// <summary>
    /// Empties the value of each rule in <paramref name="form"/> whose stored secret isn't in <paramref name="readable"/>, so
    /// the editor asks for it. Saved without typing it, the stored one stays, in case the key ring comes back.
    /// </summary>
    public static void ShowUnreadable(IReadOnlyList<GateHeaderRule> form, IReadOnlyList<GateHeaderRule> stored, IReadOnlySet<string> readable)
    {
        foreach (var (shown, _) in form.Zip(stored).Where(pair => pair.Second.SecretKey is { } key && !readable.Contains(key)))
        {
            shown.Value = null;
        }
    }

    private static string SecretName(string key) => SecretPrefix + key;

    /// <summary>Stores what <see cref="Parse"/> found, once the rules themselves are saved (same transaction).</summary>
    public static async Task SaveSecretsAsync(SecretStore? store, IReadOnlyDictionary<string, string> newSecrets, CancellationToken cancellationToken = default)
    {
        foreach (var (key, value) in newSecrets)
        {
            await (store ?? throw new InvalidOperationException("A secret header value needs the secret store.")).SetAsync(SecretName(key), value, cancellationToken);
        }
    }

    /// <summary>Marks the secrets of <paramref name="before"/> that <paramref name="after"/> no longer uses for removal with the next save.</summary>
    public static async Task DropSecretsAsync(HomePortDb db, IEnumerable<GateHeaderRule> before, IEnumerable<GateHeaderRule> after)
    {
        var names = before.Select(rule => rule.SecretKey).Except(after.Select(rule => rule.SecretKey)).OfType<string>().Select(SecretName).ToList();
        if (names.Count > 0)
        {
            db.Secrets.RemoveRange(await db.Secrets.Where(secret => names.Contains(secret.Name)).ToListAsync());
        }
    }

    /// <summary>The secret values of <paramref name="apps"/>' rules by key; one that can't be read is left out (and logged by the store).</summary>
    public static async Task<Dictionary<string, string>> ReadSecretsAsync(SecretStore store, IEnumerable<GatedApp> apps, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in apps.SelectMany(app => app.HeaderRules).Select(rule => rule.SecretKey).OfType<string>())
        {
            if (await store.GetAsync(SecretName(key), cancellationToken) is { } value)
            {
                values[key] = value;
            }
        }

        return values;
    }

    /// <summary>
    /// The stored rules as the gate applies them. Everything is checked again, so a row edited by hand, restored from a
    /// backup or saved before a name was refused can't get past <see cref="Refusal"/>: such a rule is left out. One whose
    /// value can't be used stays, without a value (<see cref="GateRouteHeader.NeedsValue"/>).
    /// </summary>
    public static IReadOnlyList<GateRouteHeader> Compile(IReadOnlyList<GateHeaderRule> rules, IReadOnlyDictionary<string, string>? secrets)
    {
        var compiled = new List<GateRouteHeader>();
        foreach (var rule in rules.Take(MaxRules))
        {
            var remove = rule.Action == GateHeaderAction.Remove;
            var value = remove ? null : rule.Secret ? rule.SecretKey is { } key ? secrets?.GetValueOrDefault(key) : null : rule.Value;
            if (!Enum.IsDefined(rule.Direction) || !Enum.IsDefined(rule.Action) || Refusal(rule.Name) is not null ||
                (rule.Secret && rule.Direction == GateHeaderDirection.Response))
            {
                continue;
            }

            if (string.IsNullOrEmpty(value) || ValueProblem(value, rule.Secret) is not null)
            {
                value = null;
            }

            compiled.Add(new GateRouteHeader(rule.Direction, rule.Action, rule.Name, value, rule.Secret));
        }

        return compiled;
    }

    /// <summary>
    /// Applies the request rules; the gate's own request changes come first, so a rule sees what the app would have got. A
    /// secret's header only ever comes from its rule, whatever the rule does and also while its value is missing, so the
    /// browser's own is taken away first.
    /// </summary>
    public static void ApplyRequest(RequestTransformContext context, GateRoute route)
    {
        foreach (var rule in route.Headers.Where(rule => rule.Direction == GateHeaderDirection.Request && (rule.Secret || rule.NeedsValue)))
        {
            RequestTransform.RemoveHeader(context, rule.Name);
        }

        foreach (var rule in route.Headers)
        {
            if (rule.Direction != GateHeaderDirection.Request)
            {
                continue;
            }

            if (rule.Action != GateHeaderAction.Add)
            {
                RequestTransform.RemoveHeader(context, rule.Name);
            }

            if (Filled(rule, route, context.HttpContext) is { Length: > 0 } value)
            {
                // .NET keeps a few names (Content-Language) with the body; without a body they have nowhere to go.
                if (!context.ProxyRequest.Headers.TryAddWithoutValidation(rule.Name, value))
                {
                    context.ProxyRequest.Content?.Headers.TryAddWithoutValidation(rule.Name, value);
                }
            }
        }
    }

    /// <summary>
    /// Applies the response rules to the app's answer. HSTS only goes out over https (browsers ignore it over http, and
    /// the standard forbids sending it there).
    /// </summary>
    public static void ApplyResponse(HttpContext http, GateRoute route)
    {
        var headers = http.Response.Headers;
        foreach (var rule in route.Headers)
        {
            if (rule.Direction != GateHeaderDirection.Response || rule.NeedsValue ||
                (IsHsts(rule.Name) && rule.Action != GateHeaderAction.Remove && !http.Request.IsHttps))
            {
                continue;
            }

            if (rule.Action != GateHeaderAction.Add)
            {
                headers.Remove(rule.Name);
            }

            if (Filled(rule, route, http) is { Length: > 0 } value)
            {
                headers[rule.Name] = StringValues.Concat(headers[rule.Name], value);
            }
        }
    }

    public static bool IsHsts(string? name) => string.Equals(name?.Trim(), "Strict-Transport-Security", StringComparison.OrdinalIgnoreCase);

    private static string? Filled(GateRouteHeader rule, GateRoute route, HttpContext http) =>
        Filled(rule, route.Host, http.Request.IsHttps, Https.EdgeRequests.ForApps(http));

    /// <summary>The value with its placeholders filled in, once (what they fill in is never read as a placeholder); a secret goes out exactly as typed.</summary>
    private static string? Filled(GateRouteHeader rule, string host, bool https, System.Net.IPAddress? client) =>
        rule.Value is null || rule.Secret ? rule.Value : Placeholder().Replace(rule.Value, match => match.Value switch
        {
            "{client-ip}" => client is null ? string.Empty : (client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client).ToString(),
            "{host}" => host,
            "{scheme}" => https ? "https" : "http",
            _ => match.Value,
        });

    /// <summary>What the rules do to one request, for "Try a request": one line a rule, never a secret's value.</summary>
    public static IReadOnlyList<string> Trial(GateRoute route, bool https, System.Net.IPAddress? client) =>
        [.. route.Headers.Select(rule =>
        {
            var where = rule.Direction == GateHeaderDirection.Request ? "To the app" : "To the browser";
            if (rule.Action == GateHeaderAction.Remove)
            {
                return $"{where}: removes {rule.Name}";
            }

            if (rule.NeedsValue)
            {
                return $"{where}: {(rule.Direction == GateHeaderDirection.Request ? "removes" : "skips")} {rule.Name}, because the rule has no value it can use. Type it in the app's settings.";
            }

            if (rule.Direction == GateHeaderDirection.Response && IsHsts(rule.Name) && !https)
            {
                return $"{where}: skips {rule.Name}, which only goes out over https";
            }

            var value = rule.Secret ? "(secret)" : Filled(rule, route.Host, https, client) is { Length: > 0 } filled ? filled : "(nothing: no client address given)";
            return $"{where}: {(rule.Action == GateHeaderAction.Add ? "adds" : "sets")} {rule.Name}: {value}";
        })];

    /// <summary>A rule in words, for previews and the approval page: "To the app: set X-Api-Key to a secret".</summary>
    public static string Describe(GateHeaderRule rule)
    {
        var where = rule.Direction == GateHeaderDirection.Request ? "to the app" : "to the browser";
        return rule.Action == GateHeaderAction.Remove
            ? $"{where}: remove {rule.Name}"
            : $"{where}: {(rule.Action == GateHeaderAction.Add ? "add" : "set")} {rule.Name} to " +
              (!rule.Secret ? $"\"{rule.Value}\"" : rule.SecretKey is null && !SecretStore.IsMasked(rule.Value) ? "a secret that still has to be typed" : "a secret");
    }

    public static string DirectionName(GateHeaderDirection direction) => direction == GateHeaderDirection.Response ? "response" : "request";

    public static string ActionName(GateHeaderAction action) => action.ToString().ToLowerInvariant();

    public static GateHeaderDirection? ParseDirection(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "request" => GateHeaderDirection.Request,
        "response" => GateHeaderDirection.Response,
        _ => null,
    };

    public static GateHeaderAction? ParseAction(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "set" => GateHeaderAction.Set,
        "add" => GateHeaderAction.Add,
        "remove" => GateHeaderAction.Remove,
        _ => null,
    };

    // RFC 9110 "token": what a header name may be made of.
    private static bool IsTokenChar(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal);

    // {word} only, so JSON in a value ({"group":...}) stays as it is.
    [GeneratedRegex(@"\{[A-Za-z][A-Za-z-]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();
}
