using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// Adding, changing and deleting groups: the one place the Groups page and <c>/api/admin/v1/groups</c> make those
/// changes, with <see cref="GroupRules"/>. Each runs inside the caller's write transaction. For a token, renaming a group
/// is High risk (forward auth tells the apps behind HomePort a person's group by its name), and so is making Co-Admin or
/// Admin the default for new accounts (new sign-ups would start there).
/// </summary>
internal static class GroupsAdmin
{
    /// <summary>What to change; null leaves a field as it is. <see cref="SetImage"/> says whether <see cref="Image"/> was given.</summary>
    internal sealed record GroupEdit(string? Name = null, bool SetImage = false, string? Image = null, bool MakeDefault = false);

    /// <param name="requireImage">The API, like Organizr's routes, needs an image; the page allows none.</param>
    public static async Task<(Group? Group, AdminError? Error)> CreateAsync(AdminCall call, GroupEdit edit, bool requireImage, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var name = edit.Name?.Trim();
        var image = string.IsNullOrWhiteSpace(edit.Image) ? null : edit.Image.Trim();
        if ((await GroupRules.CheckNameAsync(db, name, null, cancellationToken) ?? (requireImage ? GroupRules.CheckImage(image) : null)) is { } invalid)
        {
            return (null, invalid);
        }

        if (await GroupRules.NextIdAsync(db, cancellationToken) is not { } id)
        {
            return (null, new AdminError(StatusCodes.Status409Conflict, "No group levels are left"));
        }

        var group = new Group { Id = id, Name = name!, Image = image };
        if (edit.MakeDefault && await MakeDefaultAsync(call, group, cancellationToken) is { } refused)
        {
            return (null, refused);
        }

        db.Groups.Add(group);
        AdminAudit.Add(call, "group.create", AdminAudit.Describe("Group", group.Id, group.Name));
        await db.SaveChangesAsync(cancellationToken);
        return (group, null);
    }

    public static async Task<(Group? Group, AdminError? Error)> UpdateAsync(AdminCall call, int id, GroupEdit edit, bool requireImage, CancellationToken cancellationToken)
    {
        var db = call.Db;
        if (await db.Groups.FirstOrDefaultAsync(g => g.Id == id, cancellationToken) is not { } group)
        {
            return (null, NotFound);
        }

        var changed = new List<string>();
        if (edit.Name is not null && edit.Name.Trim() != group.Name)
        {
            var name = edit.Name.Trim();
            if (await GroupRules.CheckNameAsync(db, name, group.Id, cancellationToken) is { } invalid)
            {
                return (null, invalid);
            }

            if (call.HighRisk("Renaming a group", HighRefusal) is { } high)
            {
                return (null, high);
            }

            group.Name = name;
            changed.Add("name");
        }

        if (edit.SetImage)
        {
            var image = string.IsNullOrWhiteSpace(edit.Image) ? null : edit.Image.Trim();
            if (requireImage && GroupRules.CheckImage(image) is { } invalid)
            {
                return (null, invalid);
            }

            if (image != group.Image)
            {
                group.Image = image;
                changed.Add("image");
            }
        }

        // There is always exactly one default group: it moves by making another group the default, never by clearing it.
        if (edit.MakeDefault && !group.IsDefault)
        {
            if (await MakeDefaultAsync(call, group, cancellationToken) is { } refused)
            {
                return (null, refused);
            }

            changed.Add("default");
        }

        AdminAudit.Add(call, "group.update", AdminAudit.Describe("Group", group.Id, group.Name, changed));
        await db.SaveChangesAsync(cancellationToken);
        return (group, null);
    }

    /// <summary>Deletes group <paramref name="id"/> when nobody is in it; announcements shown to it and apps that let it in forget it.</summary>
    public static async Task<AdminError?> DeleteAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        var db = call.Db;
        if (await db.Groups.FirstOrDefaultAsync(g => g.Id == id, cancellationToken) is not { } group)
        {
            return NotFound;
        }

        if (await GroupRules.CheckDeleteAsync(db, group, cancellationToken) is { } refused)
        {
            return refused;
        }

        db.Groups.Remove(group);
        AdminAudit.Add(call, "group.delete", AdminAudit.Describe("Group", group.Id, group.Name));
        var lastBefore = await AdminAudit.LastIdAsync(db, cancellationToken);
        await GroupRules.ForgetAsync(db, call.Time, group.Id, cancellationToken);
        await Announcements.AnnouncementRules.ForgetGroupAsync(db, call.Caller, call.Time, group.Id, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await AdminAudit.StampViaAsync(call, lastBefore, cancellationToken);
        return null;
    }

    private static async Task<AdminError?> MakeDefaultAsync(AdminCall call, Group group, CancellationToken cancellationToken)
    {
        if (GroupRules.CheckDefault(group) is { } notAllowed)
        {
            return notAllowed;
        }

        if (group.Id <= GroupLevels.CoAdmin &&
            call.HighRisk("Making new accounts start as Co-Admins", HighRefusal) is { } high)
        {
            return high;
        }

        if (group.Id <= GroupLevels.CoAdmin && await call.ConfirmAsync(ConfirmGroup.People, cancellationToken) is { } unconfirmed)
        {
            return unconfirmed;
        }

        await GroupRules.MakeDefaultAsync(call.Db, group, cancellationToken);
        return null;
    }

    private const string HighRefusal = "That's High risk: it needs a token with admin:high, or a person on the Groups page.";

    private static readonly AdminError NotFound = new(StatusCodes.Status404NotFound, "There's no group with that level.", Code: "group.not-found");
}
