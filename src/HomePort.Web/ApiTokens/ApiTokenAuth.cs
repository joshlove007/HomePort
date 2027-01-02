using System.Net;
using HomePort.Data;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// Reads an API token from <c>Authorization: Bearer hp_...</c> or the <c>Token</c> header, once per request, and only
/// on a route under <c>/api/v2</c> (the admin API, <c>/api/admin/v1</c>, checks its bearer token through
/// <see cref="CheckAsync"/> from <c>AdminApi.AgentAuth</c>). A token works while it isn't expired or revoked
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

    private const string EndedItem = "homeport:api-token-ended";

    /// <summary>How a genuine token this request presented ended (docs/admin-api.md "Errors").</summary>
    internal enum Ended
    {
        Revoked,
        Expired,
    }

    /// <summary>Why <see cref="CheckAsync"/> refused, when the token is genuine and was revoked or has expired; else null.</summary>
    internal static Ended? EndedAs(HttpContext http) => http.Items.TryGetValue(EndedItem, out var value) ? value as Ended? : null;

    /// <summary>A valid token as the request presented it.</summary>
    internal sealed record Caller(int Id, string Name, IReadOnlyList<string> Scopes)
    {
        /// <summary>The Admin who made it, whose rights it acts with.</summary>
        public int OwnerId { get; init; }

        public string OwnerName { get; init; } = string.Empty;

        /// <summary><see cref="ApiToken.KindScript"/> or <see cref="ApiToken.KindAgent"/>.</summary>
        public string Kind { get; init; } = ApiToken.KindScript;

        /// <summary>The only owner whose items it may change (<see cref="ApiToken.OwnerScope"/>); null for no limit.</summary>
        public string? OwnerScope { get; init; }

        /// <summary>An Admin let it change its own items without approval (<see cref="ApiTokenTrust"/>).</summary>
        public bool Trusted { get; init; }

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

    /// <summary>
    /// Checks <paramref name="token"/> as presented by this request: counts and throttles failures per address, audits a
    /// known token that stopped working, notes the use. Null when it doesn't work (whatever the reason).
    /// </summary>
    internal static async Task<Caller?> CheckAsync(HttpContext http, string token, CancellationToken cancellationToken)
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
            .Select(t => new
            {
                t.Id, t.Name, t.Scopes, t.Kind, t.OwnerScope, t.TrustedSince, t.Expires, t.Revoked, t.LastUsed, t.AllowedNetworks, t.UserId,
                t.User!.Username, t.User.GroupId, t.User.Locked, t.User.Disabled,
            })
            .FirstOrDefaultAsync(cancellationToken);

        var refusal = row switch
        {
            null => hash is null ? "malformed" : "unknown",
            { Revoked: not null } => "revoked",
            { } expired when expired.Expires <= now => "expired",
            { } owner when OwnerRefusal(owner.GroupId, owner.Locked, owner.Disabled) is { } useless => useless,
            { } fenced when !string.IsNullOrWhiteSpace(fenced.AllowedNetworks) && !AllowedFrom(fenced.AllowedNetworks, AdminApi.ClientAddress.Verified(http)) =>
                "not allowed from this address",
            { } settings => SettingsRefusal(settings.Kind, settings.Scopes, settings.AllowedNetworks, settings.TrustedSince is not null, settings.Expires, settings.OwnerScope),
        };

        if (refusal is not null)
        {
            http.Items[EndedItem] = row is null ? null : row.Revoked is not null ? Ended.Revoked : row.Expires <= now ? Ended.Expired : (Ended?)null;
            limits.Hit(key);
            LogRefused(logger, from, refusal);
            // A known token that stopped working: worth an admin's attention (a script to update, or a leak). Its owner
            // and the token are named, and it shares the per-token cap of api.refused, whatever addresses it comes from.
            if (row is not null && limits.TryHit("api-refused:" + row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), AdminApi.AdminApiRefusals.Limit, AdminApi.AdminApiRefusals.Window))
            {
                db.AuditLog.Add(new AuditEntry
                {
                    Time = now,
                    UserId = row.UserId,
                    Username = row.Username,
                    Action = "apitoken.refused",
                    Detail = $"{Admin.AdminAudit.Describe("API token", row.Id, row.Name)}: {refusal}",
                    Via = Admin.AdminVia.Token(row.Id, row.Name).Stamp,
                });
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }

        // Where it was used from as far as HomePort can vouch: never an untrusted proxy's address.
        services.GetRequiredService<ApiTokenUsage>().Note(row!.Id, row.LastUsed, now, AdminApi.ClientAddress.Verified(http)?.ToString());
        var scopes = ApiTokenScopes.Parse(row.Scopes);
        return new Caller(row.Id, row.Name, scopes)
        {
            OwnerId = row.UserId,
            OwnerName = row.Username,
            Kind = row.Kind,
            OwnerScope = row.OwnerScope,
            Trusted = row.TrustedSince is not null && ApiTokenTrust.Eligible(row.Kind, row.OwnerScope, scopes),
        };
    }

    /// <summary>Why nobody can use a token that acts for this person, or null. A restore asks too (<see cref="Backups.RestoredTokens"/>).</summary>
    internal static string? OwnerRefusal(int groupId, bool locked, bool disabled) =>
        groupId != GroupLevels.Admin || locked || disabled ? "owner is locked, disabled or no longer an admin" : null;

    /// <summary>Why a token with these settings doesn't work for anyone, or null. A restore asks too.</summary>
    internal static string? SettingsRefusal(string kind, string scopes, string? networks, bool trusted, DateTime expires, string? ownerScope) =>
        expires == ApiToken.Never && ApiTokensAdmin.NeverExpiresRefusal(kind, ApiTokenScopes.Parse(scopes), networks, trusted) is not null
            ? "it never expires, which its settings don't allow"
            : ownerScope is not null && ItemOwners.Parse(ownerScope) is null ? "its owner limit isn't one HomePort knows"
            : kind != ApiToken.KindScript && ApiTokenScopes.Parse(scopes).FirstOrDefault(ApiTokensAdmin.IsForScripts) is { } scope ? $"{scope} is only for a script's token" : null;

    /// <summary>Whether <paramref name="address"/> is in one of the token's networks (any address when it has none).</summary>
    internal static bool AllowedFrom(string? networks, IPAddress? address)
    {
        if (string.IsNullOrWhiteSpace(networks))
        {
            return true;
        }

        if (address is null)
        {
            return false;
        }

        // An IPv4 client may arrive as IPv4 or IPv4-mapped IPv6, and a network may be written either way: try both forms.
        var other = address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
            : address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? address.MapToIPv6()
            : null;
        return networks.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(text => IPNetwork.TryParse(text, out var network) && (network.Contains(address) || (other is not null && network.Contains(other))));
    }

    private static string Describe(IPAddress? address) => address?.ToString() ?? "an unknown address";

    [LoggerMessage(EventId = 2401, Level = LogLevel.Warning, Message = "API token from {Address} refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string address, string reason);

    [LoggerMessage(EventId = 2402, Level = LogLevel.Debug, Message = "API token from {Address} refused: too many failed attempts")]
    private static partial void LogThrottled(ILogger logger, string address);
}
