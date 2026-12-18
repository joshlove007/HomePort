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
        builder.AddEndpointFilter((context, next) => CheckAsync(maxLevel, context, next));

    internal static ValueTask<object?> CheckAsync(int maxLevel, EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        GroupOf(context.HttpContext) <= maxLevel ? next(context) : ValueTask.FromResult<object?>(OrganizrResponse.NotAuthorized());

    /// <summary>
    /// The caller's level. Today that's the HomePort session (or guest); the API key (level 0) and the
    /// Organizr-compatible session cookie are resolved here once they exist (docs/spec/api/index.md, "Identity and authorization").
    /// </summary>
    internal static int GroupOf(HttpContext context) => CurrentUser.From(context).GroupId;
}
