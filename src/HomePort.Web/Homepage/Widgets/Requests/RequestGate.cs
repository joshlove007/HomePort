using System.Globalization;
using System.Text.Json;
using HomePort.Web.Auth;
using HomePort.Web.Compat;

namespace HomePort.Web.Homepage.Widgets.Requests;

/// <summary>
/// The checks every request widget route runs, in this order: the request must come from HomePort's own pages (or a
/// script without browser origin headers), then the item gate (plus the widget's "may request" group for searches and
/// new requests), then, for changes to existing requests, the caller must be a Co-Admin or Admin. Nothing reaches the app
/// before they all pass. The request rule is read from the request's snapshot (<see cref="HomepageWidgetContext.SnapshotAsync"/>)
/// inside the gate, and the route then talks to the app with that same snapshot through the returned context, so a save
/// in between can't allow a request with the old settings and send it with the new ones.
/// </summary>
internal static class RequestGate
{
    public const string ManagersOnly = "Only Co-Admins and Admins can change requests.";

    public const int MaxQueryLength = 100;

    private const int MaxBody = 4096;

    /// <summary>The checks for an Organizr-compatible route; failures are Organizr's envelopes.</summary>
    public static async Task<(RequestCaller? Caller, HomepageWidgetContext? Context, IResult? Failure)> CompatAsync(
        HttpContext http, string type, Func<HomepageWidgetContext, Task<HomepageGateRule>>? requestRule, bool manage)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return (null, null, CompatFormKey.NotAuthorized(http.Request));
        }

        var (context, failure) = await HomepageGate.CheckCompatAsync(http, type, Rules(requestRule));
        if (failure is not null)
        {
            return (null, null, failure.ToCompatResult());
        }

        var caller = await RequestCaller.FromAsync(http, compat: true, http.RequestAborted);
        return manage && !caller.IsManager ? (null, null, OrganizrResponse.NotAuthorized()) : (caller, context, null);
    }

    /// <summary>The checks for HomePort's own routes (the card's search and buttons); failures are <c>{"error": "..."}</c>.</summary>
    public static async Task<(RequestCaller? Caller, HomepageWidgetContext? Context, IResult? Failure)> NativeAsync(
        HttpContext http, string type, Func<HomepageWidgetContext, Task<HomepageGateRule>>? requestRule, bool manage)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return (null, null, Error(StatusCodes.Status403Forbidden, "Cross-site requests aren't allowed."));
        }

        var user = CurrentUser.From(http);
        var widget = http.RequestServices.GetRequiredService<HomepageWidgets>().Find(type)!;
        var (context, failure) = await HomepageGate.CheckAsync(http, widget, user.GroupId, Rules(requestRule));
        if (failure is not null)
        {
            return (null, null, Error(failure.Status == StatusCodes.Status401Unauthorized && user.IsSignedIn ? StatusCodes.Status403Forbidden : failure.Status, failure.Message));
        }

        var caller = await RequestCaller.FromAsync(http, compat: false, http.RequestAborted);
        return manage && !caller.IsManager ? (null, null, Error(StatusCodes.Status403Forbidden, ManagersOnly)) : (caller, context, null);
    }

    /// <summary>The widget's "may request" group as a gate rule (it has no switch of its own).</summary>
    public static HomepageGateRule RequestRule(string key, int groupId) => new(key, true, groupId);

    private static Func<HomepageWidgetContext, Task<IReadOnlyList<HomepageGateRule>>> Rules(Func<HomepageWidgetContext, Task<HomepageGateRule>>? requestRule) =>
        async context => requestRule is null ? [] : [await requestRule(context)];

    public static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    /// <summary><c>movie</c> or <c>tv</c>; null for anything else.</summary>
    public static string? MediaType(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "movie" => "movie",
        "tv" => "tv",
        _ => null,
    };

    /// <summary>A positive whole number, or null.</summary>
    public static int? Id(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    /// <summary>
    /// A season list from a route: <c>all</c> (or nothing) is every season (an empty list), else up to 100 comma-separated
    /// season numbers. Null when it's neither.
    /// </summary>
    public static List<int>? Seasons(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var seasons = parts.Select(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= 1000 ? n : -1).ToList();
        return parts.Length is > 0 and <= 100 && seasons.All(n => n >= 0) ? [.. seasons.Distinct()] : null;
    }

    /// <summary>
    /// A search as typed: trimmed, 2 to <see cref="MaxQueryLength"/> characters without control characters and not only
    /// dots (which an app that takes the search in its URL path would read as a path step); null otherwise.
    /// </summary>
    public static string? Query(string? value) =>
        value?.Trim() is { Length: >= 2 and <= MaxQueryLength } query && !query.Any(char.IsControl) && !query.All(c => c == '.') ? query : null;

    /// <summary>The card's JSON body (<c>{"type", "id", "action"}</c>, at most 4 KB); empty when it isn't one.</summary>
    public static async Task<Dictionary<string, string?>> ReadBodyAsync(HttpRequest request)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) != true || request.ContentLength is > MaxBody)
        {
            return values;
        }

        // Read at most one byte more than allowed, so a longer body is refused without reading it all.
        var buffer = new byte[MaxBody + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await request.Body.ReadAsync(buffer.AsMemory(length), request.HttpContext.RequestAborted)) > 0)
        {
            length += read;
        }

        if (length > MaxBody)
        {
            return values;
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject().Take(10))
                {
                    values[property.Name] = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.Number => property.Value.GetRawText(),
                        _ => null,
                    };
                }
            }
        }
        catch (JsonException)
        {
            values.Clear();
        }

        return values;
    }
}
