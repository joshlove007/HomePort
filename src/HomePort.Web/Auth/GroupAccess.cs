using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Auth;

/// <summary>"Level N": passes when the caller's group id is at most N. Guests are 999, so N = 998 means any signed-in user.</summary>
internal sealed class GroupRequirement(int maxLevel) : IAuthorizationRequirement
{
    public int MaxLevel { get; } = maxLevel;
}

internal sealed class GroupRequirementHandler : AuthorizationHandler<GroupRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, GroupRequirement requirement)
    {
        if (CurrentUser.From(context.User).Meets(requirement.MaxLevel))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// For pages: <c>@attribute [RequireGroup(GroupLevels.CoAdmin)]</c>. It names the policy <c>group:&lt;level&gt;</c>, which
/// <see cref="GroupPolicyProvider"/> builds, so both the endpoint middleware and Blazor's router enforce it.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
internal sealed class RequireGroupAttribute(int maxLevel) : AuthorizeAttribute(GroupPolicyProvider.PolicyName(maxLevel))
{
    public int MaxLevel { get; } = maxLevel;
}

/// <summary>Builds <c>group:&lt;level&gt;</c> policies on demand; every other policy comes from the default provider.</summary>
internal sealed class GroupPolicyProvider(IOptions<AuthorizationOptions> options) : DefaultAuthorizationPolicyProvider(options)
{
    private const string Prefix = "group:";

    public static string PolicyName(int maxLevel) => Prefix + maxLevel.ToString(CultureInfo.InvariantCulture);

    public override Task<AuthorizationPolicy?> GetPolicyAsync(string policyName) =>
        policyName.StartsWith(Prefix, StringComparison.Ordinal) &&
        int.TryParse(policyName.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var level)
            ? Task.FromResult<AuthorizationPolicy?>(new AuthorizationPolicyBuilder().AddRequirements(new GroupRequirement(level)).Build())
            : base.GetPolicyAsync(policyName);
}

internal static class GroupAccess
{
    /// <summary>
    /// For HomePort's own endpoints: <c>app.MapGet(...).RequireGroup(GroupLevels.CoAdmin)</c>. Not signed in gives 401
    /// (or a sign-in redirect for pages), signed in but not allowed gives 403. Organizr-compatible routes use
    /// <see cref="Compat.CompatAccess.RequireCompatGroup{TBuilder}"/> instead, which answers with the Organizr envelope.
    /// </summary>
    public static TBuilder RequireGroup<TBuilder>(this TBuilder builder, int maxLevel)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(new RequireGroupAttribute(maxLevel));
}
