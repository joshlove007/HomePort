using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.AdminApi;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// <c>/api/admin/v1/groups</c> (docs/admin-api.md "People and groups"): the groups a tab's <c>group</c> and
/// <c>groupMax</c> name, by level. Reading needs <c>read</c>; adding, changing and deleting them <c>users</c>, through
/// <see cref="GroupsAdmin"/> as the Groups page does.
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

    /// <summary>The body of <c>POST /groups</c> and <c>PATCH /groups/{id}</c>. <c>default: true</c> makes it the group new accounts start in.</summary>
    internal sealed class GroupBody
    {
        public string? Name { get; set; }
        public string? Image { get; set; }
        public bool? Default { get; set; }

        /// <summary>For a session that makes Co-Admin the default: these confirm it's them (<see cref="Auth.Oidc.SignInProof"/>).</summary>
        public string? CurrentPassword { get; set; }
        public string? Code { get; set; }
    }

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

        // High risk, like a rename: forward auth tells the apps behind HomePort a person's group by its name.
        groups.MapPost("/", CreateAsync)
            .RequireAdminApi(AgentScopes.Users, risk: AdminRisk.High)
            .WithIdempotency()
            .WithName("groups.create")
            .Accepts<GroupBody>("application/json")
            .WithSummary("Add a group at the next free level")
            .Produces<GroupView>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status409Conflict);

        groups.MapPatch("/{id:int}", PatchAsync)
            .RequireAdminApi(AgentScopes.Users)
            .WithName("groups.update")
            .Accepts<GroupBody>("application/json")
            .WithSummary("Rename a group, change its image or make it the default; takes If-Match")
            .Produces<GroupView>()
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        groups.MapDelete("/{id:int}", DeleteAsync)
            .RequireAdminApi(AgentScopes.Users)
            .WithName("groups.delete")
            .WithSummary("Delete a custom group nobody is in; takes If-Match")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> CreateAsync(AdminCall call, HttpRequest request, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<GroupBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (sent.Contains("default") && body.Default is null)
        {
            return ApiBody.Invalid("default is true or false.");
        }

        Group? created = null;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            (created, var refused) = await GroupsAdmin.CreateAsync(call, new GroupsAdmin.GroupEdit(body.Name, true, body.Image, body.Default == true), requireImage: true, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = GroupView.From(created!);
        return ETags.With(TypedResults.Created($"{AdminApiEndpoints.BasePath}/groups/{view.Id}", view), view.ETag);
    }

    private static async Task<IResult> PatchAsync(
        AdminCall call, int id, HttpRequest request, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<GroupBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (sent.Contains("default") && body.Default is not true)
        {
            return ApiBody.Invalid("default can only be set to true: make another group the default instead of clearing it.");
        }

        if (sent.Contains("name") && body.Name is null)
        {
            return ApiBody.Invalid("A group needs a name.");
        }

        if (body.Default == true && id <= GroupLevels.CoAdmin)
        {
            call = await Auth.Oidc.SignInProof.ForCallAsync(call, request.HttpContext, ConfirmGroup.People, body.Code, body.CurrentPassword, "making new accounts start as Co-Admins");
        }

        Group? saved = null;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await CurrentETagAsync(call.Db, id, cancellationToken) is { } etag && ETags.Mismatch(etag, ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            var edit = new GroupsAdmin.GroupEdit(sent.Contains("name") ? body.Name : null, sent.Contains("image"), body.Image, body.Default == true);
            (saved, var refused) = await GroupsAdmin.UpdateAsync(call, id, edit, requireImage: true, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = GroupView.From(saved!);
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> DeleteAsync(
        AdminCall call, int id, [Microsoft.AspNetCore.Mvc.FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var error = await AdminWrite.RunAsync(call.Db, async () =>
            await CurrentETagAsync(call.Db, id, cancellationToken) is { } etag && ETags.Mismatch(etag, ifMatch) is { } changedSince
                ? changedSince
                : await GroupsAdmin.DeleteAsync(call, id, cancellationToken), cancellationToken);
        return error?.ToProblem() ?? TypedResults.NoContent();
    }

    private static async Task<string?> CurrentETagAsync(HomePortDb db, int id, CancellationToken cancellationToken) =>
        await db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, cancellationToken) is { } group ? GroupView.From(group).ETag : null;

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
