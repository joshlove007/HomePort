namespace HomePort.Web.Auth;

/// <summary>Claim types in the HomePort session cookie. The user name uses the standard <see cref="System.Security.Claims.ClaimTypes.Name"/>.</summary>
internal static class HomePortClaims
{
    public const string UserId = "homeport:uid";

    /// <summary>The <see cref="Data.Session"/> row id; the cookie is only valid while that row is.</summary>
    public const string SessionId = "homeport:sid";

    /// <summary>The user's group level, refreshed from the database on every request.</summary>
    public const string GroupId = "homeport:gid";
}
