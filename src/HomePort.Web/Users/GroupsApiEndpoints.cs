using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// <c>/api/admin/v1/groups</c>, read only for now (docs/admin-api.md "Tabs, categories and groups"): the groups a tab's
/// <c>group</c> and <c>groupMax</c> name, by level. Changing groups will need the <c>users</c> scope.
/// </summary>
internal static class GroupsApiEndpoints
{
    /// <summary>A group. <see cref="Id"/> is its level: 0 Admin, 1 Co-Admin ... 999 Guest; lower is more privileged.</summary>
    internal sealed record GroupView(int Id, string Name, string? Image, bool Default)
    {
        [JsonIgnore]
        public string ETag => ETags.For(this);

        public static GroupView From(Group group) => new(group.Id, group.Name, group.Image, group.IsDefault);
    }

    internal sealed record GroupList(IReadOnlyList<GroupView> Items);

    public static void MapGroupsAdminApi(this RouteGroupBuilder api)
    {
        var groups = api.MapGroup("/groups").WithTags("Groups");

        groups.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("groups.list")
            .WithSummary("Every group, most privileged first")
            .Produces<GroupList>();

        groups.MapGet("/{id:int}", GetAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("groups.get")
            .WithSummary("One group by level, with its ETag")
            .Produces<GroupView>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var groups = await call.Db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(cancellationToken);
        return TypedResults.Ok(new GroupList([.. groups.Select(GroupView.From)]));
    }

    private static async Task<IResult> GetAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (await call.Db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, cancellationToken) is not { } group)
        {
            return AdminProblem.Result(StatusCodes.Status404NotFound, "group.not-found", "There's no group with that level.");
        }

        var view = GroupView.From(group);
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }
}
