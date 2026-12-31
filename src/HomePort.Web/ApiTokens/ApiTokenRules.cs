using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.ApiTokens;

/// <summary>
/// Listing API tokens for the admin page, and the database-only entry points to <see cref="ApiTokensAdmin"/>, where
/// tokens are made, revoked and cleared (Admin only, audited). The token itself is returned once and never stored.
/// </summary>
internal static class ApiTokenRules
{
    public const int NameLimit = 60;
    public const int DefaultDays = 90;
    public const int MaxDays = 365;
    public const string AdminOnly = "Only admins can manage API tokens.";

    /// <summary>A token just made: <see cref="Token"/> is the only copy there will ever be.</summary>
    internal sealed record NewApiToken(int Id, string Name, string Token, DateTime Expires);

    /// <summary>What the admin page lists; never the token or its hash, only its first few characters (<see cref="ApiToken.Prefix"/>).</summary>
    internal sealed record Row(int Id, string Name, string? Prefix, IReadOnlyList<string> Scopes, string Owner, DateTime Created, DateTime Expires, DateTime? LastUsed, DateTime? Revoked)
    {
        /// <summary><see cref="ApiToken.KindScript"/> or <see cref="ApiToken.KindAgent"/>.</summary>
        public string Kind { get; init; } = ApiToken.KindScript;

        public string? LastUsedFrom { get; init; }

        public string? AllowedNetworks { get; init; }

        /// <summary>The only owner whose items it may change; null for no limit.</summary>
        public string? OwnerScope { get; init; }

        /// <summary>The Admin it acts for.</summary>
        public int OwnerId { get; init; }

        /// <summary>Since when it applies its own changes without approval; null when it doesn't.</summary>
        public DateTime? TrustedSince { get; init; }

        public bool NeverExpires => Expires == ApiToken.Never;

        public bool IsActive(DateTime now) => Revoked is null && Expires > now;

        /// <summary><c>hp_WfR…</c>, or null for a token made before the prefix was kept.</summary>
        public string? Shown => Prefix is null ? null : Prefix + "…";
    }

    /// <summary>
    /// What the admin page shows: every token still in use (never cut off, so any can be revoked), and the newest
    /// <c>endedLimit</c> revoked or expired ones with how many there are in all.
    /// </summary>
    internal sealed record TokenList(List<Row> Active, List<Row> Ended, int EndedCount);

    /// <summary>How many revoked or expired tokens the page shows at first, and adds with each "Show more".</summary>
    public const int EndedPageSize = 50;

    /// <summary><c>hp_</c> and 32 random bytes, base64url.</summary>
    public static string Generate() => ApiTokenAuth.Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static async Task<TokenList> ListAsync(HomePortDb db, DateTime now, int endedLimit, CancellationToken cancellationToken)
    {
        var tokens = db.ApiTokens.AsNoTracking();
        var ended = tokens.Where(t => t.Revoked != null || t.Expires <= now);
        return new TokenList(
            await ReadAsync(tokens.Where(t => t.Revoked == null && t.Expires > now).OrderByDescending(t => t.Id), cancellationToken),
            await ReadAsync(ended.OrderByDescending(t => t.Id).Take(Math.Max(endedLimit, 0)), cancellationToken),
            await ended.CountAsync(cancellationToken));
    }

    private static async Task<List<Row>> ReadAsync(IQueryable<ApiToken> query, CancellationToken cancellationToken)
    {
        var rows = await query
            .Select(t => new { t.Id, t.Name, t.Prefix, t.Scopes, t.UserId, Owner = t.User!.Username, t.Created, t.Expires, t.LastUsed, t.Revoked, t.Kind, t.LastUsedFrom, t.AllowedNetworks, t.OwnerScope, t.TrustedSince })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(t => new Row(t.Id, t.Name, t.Prefix, ApiTokenScopes.Parse(t.Scopes), t.Owner, t.Created, t.Expires, t.LastUsed, t.Revoked)
        {
            Kind = t.Kind,
            LastUsedFrom = t.LastUsedFrom,
            AllowedNetworks = t.AllowedNetworks,
            OwnerScope = t.OwnerScope,
            OwnerId = t.UserId,
            TrustedSince = t.TrustedSince,
        })];
    }

    /// <summary>
    /// True when a token still in use already has this name (ignoring case and the spaces around it). Allowed, but the
    /// page warns, since two rows of the same name are hard to tell apart.
    /// </summary>
    public static bool NameInUse(IEnumerable<Row> active, string? name) =>
        name?.Trim() is { Length: > 0 } trimmed && active.Any(row => string.Equals(row.Name, trimmed, StringComparison.OrdinalIgnoreCase));

    /// <summary>Deletes every revoked or expired token (they can't be used again anyway). Returns how many. See <see cref="ApiTokensAdmin.ClearEndedAsync"/>.</summary>
    public static Task<(int Cleared, AdminError? Error)> ClearEndedAsync(HomePortDb db, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken) =>
        ApiTokensAdmin.ClearEndedAsync(PageCall(db, caller, time), cancellationToken);

    /// <summary>
    /// Makes a script token for <paramref name="caller"/>, who must be an Admin now (as re-read by the admin page). See
    /// <see cref="ApiTokensAdmin.CreateAsync"/>, which also makes agent tokens and <c>admin:high</c> ones.
    /// </summary>
    public static Task<(NewApiToken? Created, AdminError? Error)> CreateAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, string? name, int days, IEnumerable<string> scopes, CancellationToken cancellationToken) =>
        ApiTokensAdmin.CreateAsync(PageCall(db, caller, time), new ApiTokensAdmin.TokenRequest(name, days, [.. scopes]), cancellationToken);

    /// <summary>Revokes token <paramref name="id"/> at once. Revoking one that's revoked already changes nothing.</summary>
    public static Task<AdminError?> RevokeAsync(HomePortDb db, CurrentUser caller, TimeProvider time, int id, CancellationToken cancellationToken) =>
        ApiTokensAdmin.RevokeAsync(PageCall(db, caller, time), id, null, cancellationToken);

    /// <summary>An admin page's call for code that only holds a database (it can't make <c>admin:high</c> tokens, which need the scope's secrets).</summary>
    private static AdminCall PageCall(HomePortDb db, CurrentUser caller, TimeProvider time) => AdminCall.ForPage(new DatabaseOnly(db, time), caller);

    private sealed class DatabaseOnly(HomePortDb db, TimeProvider time) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(HomePortDb) ? db : serviceType == typeof(TimeProvider) ? time : null;
    }
}