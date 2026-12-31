using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>Organizr's "user object" (docs/spec/api/auth.md, <c>GET /api/v2/token/me</c>), used by the token routes.</summary>
internal static class CompatUserObject
{
    /// <summary>The object for whoever is calling: a signed-in user, the API key, or a guest.</summary>
    public static async Task<Dictionary<string, object?>> ForCallerAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var caller = CurrentUser.From(http);
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        if (caller.Id is { } id && await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is { } user)
        {
            var cookie = await CompatSession.FindCookieAsync(http, cancellationToken);
            var check = cookie is null ? null : await CompatSession.CheckAsync(http, cookie.Value.Value, cancellationToken);
            var claims = check?.State == CompatSession.TokenState.Valid && check.SessionId == caller.SessionId ? check.Claims : null;
            return await ForUserAsync(http, user, caller.SessionId, claims is null ? null : cookie!.Value.Value, claims, cancellationToken);
        }

        return await AnonymousAsync(http, CompatSession.IsApiKey(http), cancellationToken);
    }

    /// <summary>The object for <paramref name="user"/>, with <paramref name="token"/> as the caller's JWT if there is one.</summary>
    public static async Task<Dictionary<string, object?>> ForUserAsync(
        HttpContext http, User user, string? sessionId, string? token, CompatTokenClaims? claims, CancellationToken cancellationToken)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var groupName = await db.Groups.AsNoTracking().Where(g => g.Id == user.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken);
        var sessions = await db.Sessions.AsNoTracking()
            .Where(s => s.UserId == user.Id && !s.Revoked && s.Expires > now)
            .OrderBy(s => s.Created)
            .ToListAsync(cancellationToken);
        var current = sessions.FirstOrDefault(s => s.Id == sessionId);

        return new Dictionary<string, object?>
        {
            ["token"] = token,
            ["tokenDate"] = DateObject(claims?.IssuedAt.UtcDateTime ?? current?.Created),
            ["tokenExpire"] = DateObject(claims?.Expires.UtcDateTime ?? current?.Expires),
            ["username"] = user.Username,
            ["uid"] = RandomUid(),
            ["group"] = groupName ?? claims?.Group ?? string.Empty,
            ["groupID"] = user.GroupId,
            ["email"] = user.Email,
            ["image"] = await Users.Avatars.Gravatar.VisibleAsync(http.RequestServices.GetRequiredService<SettingsStore>(), user.Image, cancellationToken) ?? string.Empty,
            ["userID"] = user.Id,
            ["loggedin"] = true,
            ["locked"] = user.Locked ? 1 : 0,
            ["tokenList"] = sessions.Select(s => new Dictionary<string, object?>
            {
                // HomePort doesn't keep the tokens themselves, and session ids are not handed out.
                ["token"] = s.Id == sessionId ? token : null,
                ["ip"] = s.IpAddress,
                ["id"] = PublicSessionId(s.Id),
                ["expires"] = s.Expires.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ["created"] = s.Created.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            }).ToList(),
            ["authService"] = await http.RequestServices.GetRequiredService<PasswordSignIn>().HasTwoFactorAsync(user, cancellationToken) ? "google" : "internal",
        };
    }

    /// <summary>
    /// What <c>tokenList</c> calls a session's <c>id</c> and <c>DELETE /api/v2/token/{id}</c> takes: a number derived from a
    /// hash of the session id, not the id itself. A number like Organizr's row ids, under 2^52 so JavaScript keeps it exact.
    /// </summary>
    public static long PublicSessionId(string sessionId) =>
        long.Parse(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..13], NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static async Task<Dictionary<string, object?>> AnonymousAsync(HttpContext http, bool apiKey, CancellationToken cancellationToken)
    {
        var db = http.RequestServices.GetRequiredService<HomePortDb>();
        var guest = await db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == GroupLevels.Guest, cancellationToken);
        var admin = apiKey ? await db.Groups.AsNoTracking().Where(g => g.Id == GroupLevels.Admin).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken) : null;
        return new Dictionary<string, object?>
        {
            ["token"] = null,
            ["tokenDate"] = null,
            ["tokenExpire"] = null,
            ["username"] = apiKey ? "Organizr API" : "Guest",
            ["uid"] = RandomUid(),
            ["group"] = apiKey ? admin ?? "Admin" : guest?.Name ?? "Guest",
            ["groupID"] = apiKey ? GroupLevels.Admin : GroupLevels.Guest,
            ["email"] = null,
            ["image"] = guest?.Image ?? string.Empty,
            ["userID"] = null,
            ["loggedin"] = false,
            ["locked"] = false,
            ["tokenList"] = null,
            ["authService"] = null,
        };
    }

    // Organizr serialises PHP date objects like this (docs/spec/api/auth.md, user object).
    private static Dictionary<string, object>? DateObject(DateTime? utc) => utc is not { } value ? null : new()
    {
        ["date"] = value.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        ["timezone_type"] = 1,
        ["timezone"] = "+00:00",
    };

    private static string RandomUid() => RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 5);
}
