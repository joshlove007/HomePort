using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.ApiTokens;

/// <summary>Making and revoking API tokens (Admin only, audited). The token itself is returned once and never stored.</summary>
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
            .Select(t => new { t.Id, t.Name, t.Prefix, t.Scopes, Owner = t.User!.Username, t.Created, t.Expires, t.LastUsed, t.Revoked })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(t => new Row(t.Id, t.Name, t.Prefix, ApiTokenScopes.Parse(t.Scopes), t.Owner, t.Created, t.Expires, t.LastUsed, t.Revoked))];
    }

    /// <summary>
    /// True when a token still in use already has this name (ignoring case and the spaces around it). Allowed, but the
    /// page warns, since two rows of the same name are hard to tell apart.
    /// </summary>
    public static bool NameInUse(IEnumerable<Row> active, string? name) =>
        name?.Trim() is { Length: > 0 } trimmed && active.Any(row => string.Equals(row.Name, trimmed, StringComparison.OrdinalIgnoreCase));

    /// <summary>Deletes every revoked or expired token (they can't be used again anyway). Returns how many.</summary>
    public static async Task<(int Cleared, AdminError? Error)> ClearEndedAsync(HomePortDb db, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.Id is null)
        {
            return (0, new AdminError(StatusCodes.Status403Forbidden, AdminOnly));
        }

        var now = time.GetUtcNow().UtcDateTime;
        var cleared = await db.ApiTokens.Where(t => t.Revoked != null || t.Expires <= now).ExecuteDeleteAsync(cancellationToken);
        if (cleared > 0)
        {
            AdminAudit.Add(db, caller, time, "apitoken.clear", string.Create(CultureInfo.InvariantCulture, $"{cleared} revoked or expired API token(s)"));
            await db.SaveChangesAsync(cancellationToken);
        }

        return (cleared, null);
    }

    /// <summary>Makes a token for <paramref name="caller"/>, who must be an Admin now (as re-read by the admin page).</summary>
    public static async Task<(NewApiToken? Created, AdminError? Error)> CreateAsync(
        HomePortDb db, CurrentUser caller, TimeProvider time, string? name, int days, IEnumerable<string> scopes, CancellationToken cancellationToken)
    {
        if (caller is not { Id: { } ownerId, GroupId: GroupLevels.Admin })
        {
            return (null, new AdminError(StatusCodes.Status403Forbidden, AdminOnly));
        }

        name = name?.Trim();
        var chosen = scopes.ToList();
        if (string.IsNullOrEmpty(name))
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Give the token a name, so you know later what uses it."));
        }

        if (name.Length > NameLimit || name.Any(char.IsControl))
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, $"Use a name of at most {NameLimit} characters, on one line."));
        }

        if (days is < 1 or > MaxDays)
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, $"A token must end within 1 to {MaxDays} days."));
        }

        if (chosen.Count == 0 || !chosen.All(ApiTokenScopes.IsKnown))
        {
            return (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Choose at least one scope."));
        }

        var now = time.GetUtcNow().UtcDateTime;
        var token = Generate();
        var row = new ApiToken
        {
            Name = name,
            TokenHash = ApiToken.HashOf(token),
            Prefix = token[..ApiToken.PrefixLength],
            Scopes = ApiTokenScopes.Format(chosen),
            UserId = ownerId,
            Created = now,
            Expires = now.AddDays(days),
        };
        db.ApiTokens.Add(row);
        await db.SaveChangesAsync(cancellationToken);

        var detail = string.Create(CultureInfo.InvariantCulture, $"{AdminAudit.Describe("API token", row.Id, row.Name)}; scopes {row.Scopes}; expires {row.Expires:yyyy-MM-dd}");
        AdminAudit.Add(db, caller, time, "apitoken.create", detail);
        await db.SaveChangesAsync(cancellationToken);
        return (new NewApiToken(row.Id, row.Name, token, row.Expires), null);
    }

    /// <summary>Revokes token <paramref name="id"/> at once. Revoking one that's revoked already changes nothing.</summary>
    public static async Task<AdminError?> RevokeAsync(HomePortDb db, CurrentUser caller, TimeProvider time, int id, CancellationToken cancellationToken)
    {
        if (caller.GroupId != GroupLevels.Admin || caller.Id is null)
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        if (await db.ApiTokens.FirstOrDefaultAsync(t => t.Id == id, cancellationToken) is not { } row)
        {
            return new AdminError(StatusCodes.Status404NotFound, "That token is gone already");
        }

        if (row.Revoked is null)
        {
            row.Revoked = time.GetUtcNow().UtcDateTime;
            AdminAudit.Add(db, caller, time, "apitoken.revoke", AdminAudit.Describe("API token", row.Id, row.Name));
            await db.SaveChangesAsync(cancellationToken);
        }

        return null;
    }
}
