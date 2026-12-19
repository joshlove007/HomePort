using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Plugins;
using HomePort.Web.SelfService;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's host ping (docs/spec/api/index.md, "ping"): <c>POST /api/v2/ping</c> with <c>list</c> (one host or an
/// array, at most <see cref="MaxHosts"/>) answers <c>{"&lt;entry&gt;": ms | false | null}</c>, and
/// <c>GET /api/v2/ping/{host}</c> one value (see <see cref="HostPing"/> for what they mean). The spec's level is config
/// <c>pingAuth</c>; HomePort makes it Admin only, since it lets the caller make HomePort connect to LAN hosts, and limits
/// how often (<see cref="RequestsPerWindow"/> per <see cref="Window"/>).
/// </summary>
internal static class PingCompatEndpoints
{
    public const int MaxHosts = 10;
    public const int RequestsPerWindow = 30;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static void MapPingCompat(this RouteGroupBuilder api)
    {
        api.MapPost("/ping", (Delegate)PingListAsync).RequireCompatGroup(GroupLevels.Admin).RequireCompatFormKey();
        api.MapGet("/ping/{ping}", PingOneAsync).RequireCompatGroup(GroupLevels.Admin).RequireSameOrigin();
    }

    private static async Task<IResult> PingListAsync(HttpContext http)
    {
        var body = await CompatBody.ReadAsync(http.Request);
        var hosts = Entries(body);
        if (hosts.Count == 0)
        {
            return OrganizrResponse.Error("list was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        if (hosts.Count > MaxHosts)
        {
            return OrganizrResponse.Error($"list is over limit of: {MaxHosts.ToString(CultureInfo.InvariantCulture)}", StatusCodes.Status422UnprocessableEntity);
        }

        if (!TryCount(http))
        {
            return TooMany();
        }

        var ping = Pinger(http);
        var results = await Task.WhenAll(hosts.Select(host => ping.PingAsync(host, http.RequestAborted)));
        var data = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var i = 0; i < hosts.Count; i++)
        {
            data[hosts[i]] = results[i];
        }

        return OrganizrResponse.Success(data);
    }

    private static async Task<IResult> PingOneAsync(string ping, HttpContext http)
    {
        if (!TryCount(http))
        {
            return TooMany();
        }

        return OrganizrResponse.Success(await Pinger(http).PingAsync(ping, http.RequestAborted));
    }

    /// <summary><c>list</c> as a JSON array or string, or form values (<c>list</c>, <c>list[]</c>); commas separate hosts.</summary>
    private static List<string> Entries(CompatBody body)
    {
        var raw = new List<string>();
        if (body.Json is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            raw.AddRange(list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
        }
        else
        {
            raw.AddRange(new[] { body.Text("list"), body.Text("list[]") }.OfType<string>());
        }

        return [.. raw.SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.Ordinal)];
    }

    private static HostPing Pinger(HttpContext http) => http.RequestServices.GetService<HostPing>() ?? HostPing.Default;

    private static bool TryCount(HttpContext http)
    {
        var caller = CompatCaller.From(http);
        return http.RequestServices.GetRequiredService<RequestLimits>()
            .TryHit($"ping:{caller.Id?.ToString(CultureInfo.InvariantCulture) ?? "api"}", RequestsPerWindow, Window);
    }

    private static IResult TooMany() => OrganizrResponse.Error("Too many pings. Try again in a minute.", StatusCodes.Status429TooManyRequests);
}
