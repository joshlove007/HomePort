using System.Security.Claims;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class GroupAccessTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public GroupAccessTests(HomePortFactory factory) => _factory = factory;

    [Theory]
    [InlineData(GroupLevels.Admin, GroupLevels.CoAdmin, true)]
    [InlineData(GroupLevels.CoAdmin, GroupLevels.CoAdmin, true)]
    [InlineData(GroupLevels.User, GroupLevels.CoAdmin, false)]
    [InlineData(GroupLevels.Guest, GroupLevels.CoAdmin, false)]
    [InlineData(GroupLevels.User, GroupLevels.AnySignedIn, true)]
    [InlineData(500, GroupLevels.AnySignedIn, true)]
    [InlineData(GroupLevels.Guest, GroupLevels.AnySignedIn, false)]
    [InlineData(GroupLevels.Guest, GroupLevels.Guest, true)]
    public async Task Requirement_passes_when_the_group_id_is_at_most_the_level(int callerGroup, int maxLevel, bool allowed)
    {
        var user = callerGroup == GroupLevels.Guest ? new ClaimsPrincipal(new ClaimsIdentity()) : Sessions.CreatePrincipal(7, "someone", callerGroup, "sid");
        var authorization = _factory.Services.GetRequiredService<IAuthorizationService>();

        var result = await authorization.AuthorizeAsync(user, resource: null, new GroupRequirement(maxLevel));

        Assert.Equal(allowed, result.Succeeded);
        Assert.Equal(allowed, CurrentUser.From(user).Meets(maxLevel));
    }

    [Fact]
    public void Anyone_not_signed_in_is_a_guest()
    {
        var guest = CurrentUser.From(new ClaimsPrincipal(new ClaimsIdentity()));

        Assert.False(guest.IsSignedIn);
        Assert.Equal(GroupLevels.Guest, guest.GroupId);
    }

    [Fact]
    public async Task The_page_attribute_is_a_policy_the_blazor_router_also_enforces()
    {
        // AuthorizeRouteView only understands IAuthorizeData, so the level has to travel as a named policy.
        var policy = await AuthorizationPolicy.CombineAsync(
            _factory.Services.GetRequiredService<IAuthorizationPolicyProvider>(), [new RequireGroupAttribute(GroupLevels.CoAdmin)]);

        var requirement = Assert.IsType<GroupRequirement>(Assert.Single(policy!.Requirements));
        Assert.Equal(GroupLevels.CoAdmin, requirement.MaxLevel);
    }
}
