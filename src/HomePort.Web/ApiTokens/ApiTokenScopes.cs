using HomePort.Web.Compat;
using HomePort.Web.Gate;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// What an API token may do. Tokens only ever act on the Organizr-compatible API under <c>/api/v2</c>; a route their
/// scopes don't cover sees a guest, as if no token had been sent.
/// </summary>
internal static class ApiTokenScopes
{
    public const string ConfigRead = "config:read";
    public const string ConfigWrite = "config:write";
    public const string HomepageRead = "homepage:read";
    public const string ForwardAuth = "forward-auth";
    public const string GateRead = "gate:read";
    public const string GateWrite = "gate:write";
    public const string Admin = "admin";

    /// <summary>Every scope with what it allows, in the order the admin page lists them.</summary>
    public static IReadOnlyList<(string Name, string Description)> All { get; } =
    [
        (ConfigRead, "Read the config: GET /api/v2/config, /config/{key} and /config/search/{term}. Secrets read ***Secure***."),
        (ConfigWrite, "Rotate credentials: PUT /api/v2/config with widget, app sign-on and client secret keys. Never sign-in or trust settings, addresses or the API key."),
        (HomepageRead, "Read homepage widget data: GET /api/v2/homepage/... (not donations)."),
        (ForwardAuth, "Pass the Organizr-compatible forward-auth check, /api/v2/auth/{group}, as an admin."),
        (GateRead, "Read the built-in gate: GET /api/v2/gate/apps, /apps/{id}, /health and /settings."),
        (GateWrite, "Change the built-in gate: everything gate:read allows, plus PATCH /api/v2/gate/apps/{id}, PUT /api/v2/gate/settings and POST /api/v2/gate/import. Never path-mode apps."),
        (Admin, "Everything the Organizr API key can do, on every /api/v2 route."),
    ];

    private const string ApiPrefix = CompatEndpoints.BasePath + "/";

    /// <summary>A scope of the Organizr-compatible API or of the admin API (<see cref="AdminApi.AgentScopes"/>).</summary>
    public static bool IsKnown(string scope) => All.Any(s => s.Name == scope) || AdminApi.AgentScopes.IsKnown(scope);

    /// <summary>
    /// The stored form: known scopes only, once each, in <see cref="All"/>'s order then the admin API's, space separated.
    /// </summary>
    public static string Format(IEnumerable<string> scopes)
    {
        var set = scopes.ToHashSet(StringComparer.Ordinal);
        return string.Join(' ', All.Select(s => s.Name).Concat(AdminApi.AgentScopes.Names).Distinct(StringComparer.Ordinal).Where(set.Contains));
    }

    public static IReadOnlyList<string> Parse(string? stored) =>
        [.. (stored ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(IsKnown)];

    /// <summary>
    /// Whether a token with <paramref name="scopes"/> acts on this request: decided by the route the request matched
    /// (its pattern and method), never by the raw path, so encodings and case can't sneak past it.
    /// </summary>
    public static bool Covers(IReadOnlyCollection<string> scopes, HttpContext http) =>
        Route(http) is { } route && Covers(scopes, route.Pattern, http.Request.Method, route.ForwardAuth);

    internal static bool Covers(IReadOnlyCollection<string> scopes, string pattern, string method, bool forwardAuth)
    {
        if (!IsApiRoute(pattern))
        {
            return false;
        }

        if (scopes.Contains(Admin))
        {
            return true;
        }

        var read = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        return (scopes.Contains(ConfigRead) && read && IsConfig(pattern)) ||
               (scopes.Contains(ConfigWrite) && HttpMethods.IsPut(method) && Same(pattern, ConfigPath)) ||
               (scopes.Contains(HomepageRead) && read && IsHomepageRead(pattern)) ||
               (scopes.Contains(ForwardAuth) && forwardAuth) ||
               (scopes.Contains(GateRead) && read && IsGate(pattern)) ||
               (scopes.Contains(GateWrite) && IsGate(pattern));
    }

    /// <summary>Whether the request matched a route where a token could act at all (checked before looking one up).</summary>
    public static bool IsApiRequest(HttpContext http) => Route(http) is not null;

    private const string ConfigPath = "/api/v2/config";
    private const string HomepagePath = "/api/v2/homepage/";
    private const string DonatePath = "/api/v2/homepage/donate";
    private const string GatePath = "/api/v2/gate";

    private static (string Pattern, bool ForwardAuth)? Route(HttpContext http)
    {
        if (http.GetEndpoint() is not RouteEndpoint endpoint || endpoint.RoutePattern.RawText is not { } raw)
        {
            return null;
        }

        var pattern = "/" + raw.TrimStart('/');
        return IsApiRoute(pattern) ? (pattern, endpoint.Metadata.Any(m => ReferenceEquals(m, ForwardAuthSetup.Marker))) : null;
    }

    private static bool IsApiRoute(string pattern) => pattern.StartsWith(ApiPrefix, StringComparison.OrdinalIgnoreCase);

    private static bool IsGate(string pattern) => pattern.StartsWith(GatePath + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsConfig(string pattern) =>
        Same(pattern, ConfigPath) || pattern.StartsWith(ConfigPath + "/", StringComparison.OrdinalIgnoreCase);

    // Donations start a payment, even on GET.
    private static bool IsHomepageRead(string pattern) =>
        pattern.StartsWith(HomepagePath, StringComparison.OrdinalIgnoreCase) &&
        !Same(pattern, DonatePath) &&
        !pattern.StartsWith(DonatePath + "/", StringComparison.OrdinalIgnoreCase);

    private static bool Same(string pattern, string path) => string.Equals(pattern.TrimEnd('/'), path, StringComparison.OrdinalIgnoreCase);
}
