using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr-compatible group routes, docs/spec/api/users-groups.md. All need level 1. HomePort groups have no separate
/// row id, so <c>{id}</c> is the group's level (<c>group_id</c>).
/// </summary>
internal static class GroupsCompatEndpoints
{
    public static RouteGroupBuilder MapGroupsCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/groups", ListAsync).RequireCompatGroup(GroupLevels.CoAdmin).WithCompatQuery("includeUsers");
        api.MapGet("/groups/{id:int}", GetAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapPost("/groups", CreateAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapPut("/groups/{id:int}", UpdateAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapDelete("/groups/{id:int}", DeleteAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        return api;
    }

    private static async Task<IResult> ListAsync(HttpContext http, HomePortDb db)
    {
        var groups = (await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(http.RequestAborted)).Select(CompatRows.Group);
        return http.Request.Query.ContainsKey("includeUsers")
            ? OrganizrResponse.Success(new { groups, users = await UsersCompatEndpoints.UserRowsAsync(db, http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted) })
            : OrganizrResponse.Success(new { groups });
    }

    private static async Task<IResult> GetAsync(int id, HttpContext http, HomePortDb db)
    {
        var group = await db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, http.RequestAborted);
        return OrganizrResponse.Success(group is null ? null : CompatRows.Group(group));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var body = await CompatBody.ReadAsync(http.Request);
        var name = body.Text("group")?.Trim();
        var image = body.Text("image")?.Trim();
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            if ((await GroupRules.CheckNameAsync(db, name, null, cancellationToken) ?? GroupRules.CheckImage(image)) is { } invalid)
            {
                return invalid;
            }

            // Any group_id sent is ignored, as in Organizr.
            if (await GroupRules.NextIdAsync(db, cancellationToken) is not { } id)
            {
                return new AdminError(StatusCodes.Status409Conflict, "No group levels are left");
            }

            var group = new Group { Id = id, Name = name!, Image = image };
            if (body.Flag("default"))
            {
                await GroupRules.MakeDefaultAsync(db, group, cancellationToken);
            }

            db.Groups.Add(group);
            AdminAudit.Add(db, CompatCaller.From(http), time, "group.create", AdminAudit.Describe("Group", group.Id, group.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Group added");
    }

    private static async Task<IResult> UpdateAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        // Organizr's message really says "category" here.
        var notFound = new AdminError(StatusCodes.Status404NotFound, "No category info found");
        if (!await db.Groups.AnyAsync(g => g.Id == id, cancellationToken))
        {
            return notFound.ToCompatResult();
        }

        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        if (body.Has("group_id"))
        {
            return OrganizrResponse.Error("Cannot change group_id", StatusCodes.Status409Conflict);
        }

        var caller = CompatCaller.From(http);
        (string? Stamp, AdminError? Error) confirmation = default;
        var needsProof = body.Flag("default") && id <= GroupLevels.CoAdmin && CompatCaller.IsPerson(http, caller);
        if (needsProof)
        {
            confirmation = await Auth.Oidc.SignInProof.ForApiAsync(
                http, caller, ConfirmGroup.People, body.Text("code"), body.Text("current_password"), "making new accounts start as Co-Admins", passwordField: "current_password");
            db.ChangeTracker.Clear();
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var group = await db.Groups.FirstOrDefaultAsync(g => g.Id == id, cancellationToken);
            if (group is null)
            {
                return notFound;
            }

            var changed = new List<string>();
            if (body.Has("group"))
            {
                var name = body.Text("group")?.Trim();
                if (await GroupRules.CheckNameAsync(db, name, group.Id, cancellationToken) is { } invalid)
                {
                    return invalid;
                }

                group.Name = name!;
                changed.Add("group");
            }

            if (body.Has("image"))
            {
                var image = body.Text("image")?.Trim();
                if (GroupRules.CheckImage(image) is { } invalid)
                {
                    return invalid;
                }

                group.Image = image;
                changed.Add("image");
            }

            // There is always exactly one default group: it moves by making another group the default, never by clearing it.
            if (body.Has("default") && body.Flag("default") && !group.IsDefault)
            {
                if (GroupRules.CheckDefault(group) is { } invalid)
                {
                    return invalid;
                }

                if (group.Id <= GroupLevels.CoAdmin &&
                    (needsProof ? confirmation.Error ?? await Auth.Oidc.SignInProof.StillAsync(db, caller, confirmation.Stamp, cancellationToken) : NotWithTheKey) is { } refused)
                {
                    return refused;
                }

                await GroupRules.MakeDefaultAsync(db, group, cancellationToken);
                changed.Add("default");
            }

            AdminAudit.Add(db, CompatCaller.From(http), time, "group.update", AdminAudit.Describe("Group", group.Id, group.Name, changed));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Group info updated");
    }

    private static readonly AdminError NotWithTheKey = new(StatusCodes.Status403Forbidden,
        "The API key and tokens can't make new accounts start as Co-Admins here. An Admin does it on HomePort's Groups page.");

    private static async Task<IResult> DeleteAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var group = await db.Groups.FirstOrDefaultAsync(g => g.Id == id, cancellationToken);
            if (group is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "id not found");
            }

            if (await GroupRules.CheckDeleteAsync(db, group, cancellationToken) is { } refused)
            {
                return refused;
            }

            db.Groups.Remove(group);
            AdminAudit.Add(db, CompatCaller.From(http), time, "group.delete", AdminAudit.Describe("Group", group.Id, group.Name));
            await GroupRules.ForgetAsync(db, time, group.Id, cancellationToken);
            await Announcements.AnnouncementRules.ForgetGroupAsync(db, CompatCaller.From(http), time, group.Id, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Group deleted", statusCode: StatusCodes.Status204NoContent);
    }
}
