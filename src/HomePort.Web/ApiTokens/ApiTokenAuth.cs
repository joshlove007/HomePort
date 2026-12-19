using System.Net;
using HomePort.Data;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// Reads an API token from <c>Authorization: Bearer hp_...</c> or the <c>Token</c> header, once per request, and only
/// on a route under <c>/api/v2</c>, the only place a token can act. A token works while it isn't expired or revoked
/// and its owner is still an Admin who is neither locked nor disabled (as sessions require). Failed attempts are
/// counted per client address; past
/// <see cref="FailureLimit"/> in <see cref="FailureWindow"/>, every token from that address is refused for a while.
/// A token never signs anyone in: it sets no cookie, starts no session and counts nowhere but the compat routes.
/// </summary>
internal static partial class ApiTokenAuth
{
    public const string Prefix = "hp_";

    /// <summary>The random part: 32 bytes, base64url without padding.</summary>
    public const int RandomLength = 43;

    public const int FailureLimit = 10;

    public static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    private const string Item = "homeport:api-token";

    /// <summary>A valid token as the request presented it.</summary>
    internal sealed record Caller(int Id, string Name, IReadOnlyList<string> Scopes)
    {
        /// <summary>How the audit log and forward auth name the caller.</summary>
        public string Username => "API token: " + Name;
    }

    /// <summary>Checks the request's token, if it has one, and remembers the answer for <see cref="Covering"/>.</summary>
    public static async Task ResolveAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (http.Items.ContainsKey(Item))
        {
            return;
        }

        http.Items[Item] = null;
        if (Presented(http.Request) is { } token && ApiTokenScopes.IsApiRequest(http))
        {
            http.Items[Item] = await CheckAsync(http, token, cancellationToken);
        }
    }

    /// <summary>The request's valid token when its scopes cover the route the request matched; else null.</summary>
    public static Caller? Covering(HttpContext http) =>
        http.Items.TryGetValue(Item, out var value) && value is Caller caller && ApiTokenScopes.Covers(caller.Scopes, http) ? caller : null;

    /// <summary>The token in <c>Authorization: Bearer</c> or <c>Token</c>, when it has HomePort's prefix.</summary>
    internal static string? Presented(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
            authorization[7..].Trim() is { } bearer && bearer.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return bearer;
        }

        var header = request.Headers["Token"].ToString().Trim();
        return header.StartsWith(Prefix, StringComparison.Ordinal) ? header : null;
    }

    internal static bool IsWellFormed(string token) =>
        token.Length == Prefix.Length + RandomLength &&
        token.StartsWith(Prefix, StringComparison.Ordinal) &&
        token.AsSpan(Prefix.Length).ContainsAnyExcept(Base64UrlCharacters) is false;

    private static readonly System.Buffers.SearchValues<char> Base64UrlCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    private static async Task<Caller?> CheckAsync(HttpContext http, string token, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ApiTokenAuth).FullName!);
        var limits = services.GetRequiredService<RequestLimits>();
        var address = http.Connection.RemoteIpAddress;
        var key = "api-token-ip:" + (address?.ToString() ?? "unknown");
        var from = Describe(address);
        if (limits.IsLimited(key, FailureLimit, FailureWindow))
        {
            LogThrottled(logger, from);
            return null;
        }

        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var hash = IsWellFormed(token) ? ApiToken.HashOf(token) : null;
        var db = services.GetRequiredService<HomePortDb>();
        var row = hash is null ? null : await db.ApiTokens.AsNoTracking()
            .Where(t => t.TokenHash == hash)
            .Select(t => new { t.Id, t.Name, t.Scopes, t.Expires, t.Revoked, t.LastUsed, t.User!.GroupId, t.User.Locked, t.User.Disabled })
            .FirstOrDefaultAsync(cancellationToken);

        var refusal = row switch
        {
            null => hash is null ? "malformed" : "unknown",
            { Revoked: not null } => "revoked",
            { } expired when expired.Expires <= now => "expired",
            { } owner when owner.GroupId != GroupLevels.Admin || owner.Locked || owner.Disabled => "owner is locked, disabled or no longer an admin",
            _ => null,
        };

        if (refusal is not null)
        {
            limits.Hit(key);
            LogRefused(logger, from, refusal);
            if (row is not null)
            {
                // A known token that stopped working: worth an admin's attention (a script to update, or a leak).
                db.AuditLog.Add(new AuditEntry
                {
                    Time = now,
                    Action = "apitoken.refused",
                    Detail = $"{Admin.AdminAudit.Describe("API token", row.Id, row.Name)}: {refusal}",
                });
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }

        services.GetRequiredService<ApiTokenUsage>().Note(row!.Id, row.LastUsed, now);
        return new Caller(row.Id, row.Name, ApiTokenScopes.Parse(row.Scopes));
    }

    private static string Describe(IPAddress? address) => address?.ToString() ?? "an unknown address";

    [LoggerMessage(EventId = 2401, Level = LogLevel.Warning, Message = "API token from {Address} refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string address, string reason);

    [LoggerMessage(EventId = 2402, Level = LogLevel.Debug, Message = "API token from {Address} refused: too many failed attempts")]
    private static partial void LogThrottled(ILogger logger, string address);
}
