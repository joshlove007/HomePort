using HomePort.Web.Auth;

namespace HomePort.Web.Compat;

/// <summary>The Organizr-style level check for compat routes.</summary>
internal static class CompatAccess
{
    /// <summary>
    /// <c>api.MapGet(...).RequireCompatGroup(GroupLevels.CoAdmin)</c>: callers above the level get Organizr's 401
    /// "Not Authorized" envelope, signed in or not.
    /// </summary>
    public static TBuilder RequireCompatGroup<TBuilder>(this TBuilder builder, int maxLevel)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter((context, next) => CheckAsync(maxLevel, context, next)).WithMetadata(new CompatGroupLevel(maxLevel));

    internal static ValueTask<object?> CheckAsync(int maxLevel, EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        GroupOf(context.HttpContext) <= maxLevel ? next(context) : ValueTask.FromResult<object?>(OrganizrResponse.NotAuthorized());

    /// <summary>
    /// The caller's level (docs/spec/api/index.md, "Identity and authorization"): 0 with the API key, else the session's
    /// group (HomePort or Organizr-compatible cookie, see <see cref="CompatAuthenticationHandler"/>), else guest.
    /// </summary>
    internal static int GroupOf(HttpContext context) => CompatCaller.From(context).GroupId;
}

/// <summary>
/// Who is calling a compat route, for checks inside the handler. Like <see cref="CurrentUser.From(HttpContext)"/>, but
/// the install API key counts as level 0 (it wins over a session's group): with a session it's that user at level 0,
/// without one the synthetic <c>Organizr API</c> caller with no user id, so rules about "your own account" never match
/// it. An API token whose scopes cover the route is the synthetic <c>API token: &lt;name&gt;</c> caller at level 0.
/// Only compat routes use this; the API key and tokens grant nothing on HomePort's own pages and endpoints.
/// </summary>
internal static class CompatCaller
{
    public const string ApiKeyUsername = "Organizr API";

    /// <summary>
    /// Whether a person's session makes this call, so it can ask them to confirm it's them. Not with the API key, also
    /// when a session came along: that's somebody else's say.
    /// </summary>
    public static bool IsPerson(HttpContext context, CurrentUser caller) => caller.SessionId is not null && !CompatSession.IsApiKey(context);

    public static CurrentUser From(HttpContext context)
    {
        if (ApiTokens.ApiTokenAuth.Covering(context) is { } token)
        {
            return new CurrentUser(null, token.Username, Data.GroupLevels.Admin, null)
            {
                IsScopedToken = !token.Scopes.Contains(ApiTokens.ApiTokenScopes.Admin),
            };
        }

        var user = CurrentUser.From(context);
        if (!CompatSession.IsApiKey(context))
        {
            return user;
        }

        return user.IsSignedIn ? user with { GroupId = Data.GroupLevels.Admin } : new CurrentUser(null, ApiKeyUsername, Data.GroupLevels.Admin, null);
    }
}
