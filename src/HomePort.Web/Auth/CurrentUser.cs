using System.Globalization;
using System.Security.Claims;
using HomePort.Data;

namespace HomePort.Web.Auth;

/// <summary>Who is calling. Anyone not signed in is a guest (group 999).</summary>
internal sealed record CurrentUser(int? Id, string? Username, int GroupId, string? SessionId)
{
    public static CurrentUser Guest { get; } = new(null, null, GroupLevels.Guest, null);

    public bool IsSignedIn => Id is not null;

    /// <summary>
    /// An API token without the <c>admin</c> scope (only <c>CompatCaller</c> sets it): level 0 on the routes its scopes
    /// cover, but never an admin for what those routes decide by level, such as the config keys it may write.
    /// </summary>
    public bool IsScopedToken { get; init; }

    /// <summary>True when this caller passes a "level <paramref name="maxLevel"/>" check.</summary>
    public bool Meets(int maxLevel) => GroupLevels.Allows(GroupId, maxLevel);

    public static CurrentUser From(HttpContext context) => From(context.User);

    public static CurrentUser From(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true ||
            !int.TryParse(user.FindFirstValue(HomePortClaims.UserId), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            !int.TryParse(user.FindFirstValue(HomePortClaims.GroupId), NumberStyles.None, CultureInfo.InvariantCulture, out var groupId))
        {
            return Guest;
        }

        return new CurrentUser(id, user.Identity.Name, groupId, user.FindFirstValue(HomePortClaims.SessionId));
    }
}
