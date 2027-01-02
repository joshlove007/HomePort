using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Users;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr-compatible user routes, docs/spec/api/users-groups.md. Rows never include password hashes or tokens, and
/// the security divergences from auth-and-sso.md §9 apply (no empty group_id, only admins make admins).
/// </summary>
internal static class UsersCompatEndpoints
{
    public static RouteGroupBuilder MapUsersCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/users", ListAsync).RequireCompatGroup(GroupLevels.CoAdmin).WithCompatQuery("includeGroups");
        api.MapGet("/users/{id:int}", GetAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        // Organizr has no form key on this route; HomePort checks the origin anyway because it accepts forms.
        api.MapPost("/users", CreateAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapPut("/users/{id:int}", UpdateAsync).RequireCompatGroup(GroupLevels.AnySignedIn);
        api.MapDelete("/users/{id:int}", DeleteAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        return api;
    }

    internal static async Task<List<object>> UserRowsAsync(HomePortDb db, SettingsStore settings, CancellationToken cancellationToken)
    {
        var gravatar = await Gravatar.IsOnAsync(settings, cancellationToken);
        var names = await db.Groups.AsNoTracking().ToDictionaryAsync(g => g.Id, g => g.Name, cancellationToken);
        var users = await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(cancellationToken);
        return [.. users.Select(u => CompatRows.User(u, names.GetValueOrDefault(u.GroupId), gravatar))];
    }

    private static async Task<IResult> ListAsync(HttpContext http, HomePortDb db)
    {
        var users = await UserRowsAsync(db, http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        // A bare array, as real Organizr answers (the spec's {"users": [...]} only holds with includeGroups).
        if (!http.Request.Query.ContainsKey("includeGroups"))
        {
            return OrganizrResponse.Success(users);
        }

        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(http.RequestAborted);
        return OrganizrResponse.Success(new { users, groups = groups.Select(CompatRows.Group) });
    }

    /// <summary>No 404 here: an unknown id answers 200 with null data, as in Organizr.</summary>
    private static async Task<IResult> GetAsync(int id, HttpContext http, HomePortDb db)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, http.RequestAborted);
        if (user is null)
        {
            return OrganizrResponse.Success();
        }

        var groupName = await db.Groups.Where(g => g.Id == user.GroupId).Select(g => g.Name).FirstOrDefaultAsync(http.RequestAborted);
        var gravatar = await Gravatar.IsOnAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        return OrganizrResponse.Success(CompatRows.User(user, groupName, gravatar));
    }

    private static async Task<IResult> CreateAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var body = await CompatBody.ReadAsync(http.Request);
        // Usually an ordinary group. When Co-Admin is the default one, this makes a Co-Admin.
        var caller = CompatCaller.From(http);
        var person = CompatCaller.IsPerson(http, caller);
        (string? Stamp, AdminError? Error) confirmation = default;
        if (person && await MakesAdminAsync(db, cancellationToken))
        {
            confirmation = await Auth.Oidc.SignInProof.ForApiAsync(http, caller, ConfirmGroup.People, body.Text("code"), body.Text("current_password"), ProofFor, passwordField: "current_password");
            db.ChangeTracker.Clear();
        }

        // One write transaction, so two requests for the same name or email can't both pass the uniqueness check.
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var (user, invalid) = await UserRules.CreateAsync(db, body.Text("username"), body.Text("password"), body.Text("email"), emailRequired: true, time, cancellationToken);
            if (invalid is not null)
            {
                return invalid;
            }

            if (user!.GroupId <= GroupLevels.CoAdmin &&
                (!person ? KeyRefused : confirmation.Error ?? await Auth.Oidc.SignInProof.StillAsync(db, caller, confirmation.Stamp, cancellationToken)) is { } refused)
            {
                return refused;
            }

            db.Users.Add(user);
            await db.SaveChangesAsync(cancellationToken);
            AdminAudit.Add(db, caller, time, "user.create", AdminAudit.Describe("User", user.Id, user.Username) + AdminAudit.InGroup(user.GroupId));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "User created");
    }

    private static async Task<IResult> UpdateAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var caller = CompatCaller.From(http);
        if (caller.Id != id && !caller.Meets(GroupLevels.CoAdmin))
        {
            return OrganizrResponse.NotAuthorized();
        }

        var notFound = new AdminError(StatusCodes.Status404NotFound, "User was not found");
        if (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } target)
        {
            return notFound.ToCompatResult();
        }

        if (UserRules.CheckCanManage(caller, target) is { } notAdmin)
        {
            return notAdmin.ToCompatResult();
        }

        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        // Your own user name, password or email address takes your current password (current_password), or a stolen session
        // could replace one and take the account over (a new name can be another person's directory login). Checked before
        // the write transaction: a directory can be slow.
        (string? Stamp, AdminError? Error) confirmation = default;
        if (caller.Id == id && ChangesCredential(target, body))
        {
            confirmation = await OwnerConfirmation.CheckAsync(
                http, target, body.Text("current_password"), "Send current_password to change your own user name, password or email address.");
            // The check may have left the account tracked, as it was before the transaction.
            db.ChangeTracker.Clear();
        }

        // Another Admin's or Co-Admin's, and making someone one, takes the caller's own (SignInProof).
        var person = CompatCaller.IsPerson(http, caller);
        if (person && NeedsProof(caller, target, body))
        {
            confirmation = await Auth.Oidc.SignInProof.ForApiAsync(http, caller, ConfirmGroup.People, body.Text("code"), body.Text("current_password"), ProofFor, passwordField: "current_password");
            db.ChangeTracker.Clear();
        }

        string? previousImage = null, newImage = null;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            // Checked again inside the transaction, so the last-admin guard sees what gets saved.
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
            if (user is null)
            {
                return notFound;
            }

            previousImage = user.Image;
            // A token or the API key has nobody to ask.
            if (!person && ChangesAdmin(user, body))
            {
                return KeyRefused;
            }

            var changed = new List<string>();
            var needsProof = person && NeedsProof(caller, user, body);
            var unconfirmed = caller.Id == id && ChangesCredential(user, body) && user.SecurityStamp != confirmation.Stamp;
            if ((UserRules.CheckCanManage(caller, user) ?? await ApplyAsync(http.RequestServices, db, time, caller, body, user, changed, cancellationToken)) is { } invalid)
            {
                return invalid;
            }

            if (needsProof && (confirmation.Error ?? await Auth.Oidc.SignInProof.StillAsync(db, caller, confirmation.Stamp, cancellationToken)) is { } notConfirmed)
            {
                return notConfirmed;
            }

            // Only after the field rules, so a request that can't be saved anyway says why.
            if (unconfirmed)
            {
                return confirmation.Error ?? new AdminError(StatusCodes.Status409Conflict, "Your account changed meanwhile. Please try again.");
            }

            if (changed.Contains("password"))
            {
                await UserRules.RevokeSessionsAfterPasswordChangeAsync(db, caller, user.Id, time.GetUtcNow().UtcDateTime, cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "user.update", AdminAudit.Describe("User", user.Id, user.Username, changed));
            await db.SaveChangesAsync(cancellationToken);
            newImage = user.Image;
            return null;
        }, cancellationToken);
        if (error is null && previousImage != newImage)
        {
            // A replaced uploaded or synced picture would otherwise stay on disk.
            await http.RequestServices.GetRequiredService<AvatarFiles>().DeleteIfUnusedAsync(db, previousImage, cancellationToken);
        }

        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "User info updated");
    }

    /// <summary>Whether the body gives another user name to sign in with, a new password or another address for reset links.</summary>
    private static bool ChangesCredential(User user, CompatBody body) =>
        !string.IsNullOrEmpty(body.Text("password")) ||
        (body.Text("username")?.Trim() is { Length: > 0 } username && !UserRules.SameIdentifier(username, user.Username)) ||
        (body.Text("email")?.Trim() is { Length: > 0 } email && !UserRules.SameIdentifier(email, user.Email));

    private const string ProofFor = "changing who can act as an Admin or Co-Admin";

    private static AdminError KeyRefused => new(StatusCodes.Status403Forbidden,
        "The Organizr API key and /api/v2 tokens can't add, change or delete an Admin or Co-Admin. Use Admin > Users, or the admin API with an admin:high token.");

    private static async Task<bool> MakesAdminAsync(HomePortDb db, CancellationToken cancellationToken) =>
        await db.Groups.AnyAsync(g => g.IsDefault && g.Id <= GroupLevels.CoAdmin, cancellationToken);

    /// <summary>Whether the body really changes an Admin's or Co-Admin's account, or makes or unmakes one.</summary>
    private static bool ChangesAdmin(User user, CompatBody body)
    {
        var moves = body.TryInt("group_id", out var groupId) && groupId != user.GroupId;
        return user.GroupId <= GroupLevels.CoAdmin
            ? moves || ChangesCredential(user, body) || (body.Has("locked") && body.Flag("locked") != user.Locked)
            : moves && groupId <= GroupLevels.CoAdmin;
    }

    private static bool NeedsProof(CurrentUser caller, User user, CompatBody body) =>
        caller.Id != user.Id &&
        ChangesAdmin(user, body);

    /// <summary>The PUT rules, in the spec's order. Nothing is saved when one fails.</summary>
    private static async Task<AdminError?> ApplyAsync(
        IServiceProvider services, HomePortDb db, TimeProvider time, CurrentUser caller, CompatBody body, User user, List<string> changed, CancellationToken cancellationToken)
    {
        var identifierChanged = false;
        if (body.Has("username"))
        {
            var username = body.Text("username")?.Trim();
            if (await UserRules.CheckUsernameAsync(db, username, user.Id, cancellationToken) is { } error)
            {
                return error;
            }

            identifierChanged |= !UserRules.SameIdentifier(username, user.Username);
            user.Username = username!;
            changed.Add("username");
        }

        if (body.Has("email"))
        {
            var email = body.Text("email")?.Trim();
            if (await UserRules.CheckEmailAsync(db, email, user.Id, cancellationToken) is { } error)
            {
                return error;
            }

            identifierChanged |= !UserRules.SameIdentifier(email, user.Email);
            changed.Add(AdminEmailChanges.InEntry(user.Email, email));
            await UserRules.SetEmailAsync(db, user, email, caller, cancellationToken);
        }

        // Sending the same values back (as a profile form does) isn't a change.
        if (identifierChanged)
        {
            UserRules.NoteIdentifierChange(caller, user);
        }

        // An admin editing themself stays an admin (Organizr does the same).
        if (body.Has("group_id") && !(caller.Id == user.Id && caller.GroupId == GroupLevels.Admin))
        {
            // Organizr turns an empty value into 0 (Admin); HomePort refuses it.
            if (!body.TryInt("group_id", out var groupId))
            {
                return AdminError.Invalid("group_id");
            }

            if (await UserRules.CheckGroupChangeAsync(db, caller, user, groupId, cancellationToken) is { } error)
            {
                return error;
            }

            if (caller.SessionId is not null && !caller.IsScopedToken &&
                await Users.UserFormSave.PromotionNeedsPageAsync(services, user.GroupId, groupId, cancellationToken))
            {
                return new AdminError(StatusCodes.Status403Forbidden, Users.UserFormSave.PromoteOnUsersPage);
            }

            if (groupId != user.GroupId)
            {
                changed.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"group {user.GroupId} to {groupId}"));
                if (await Auth.DirectoryGroups.DirectoryGroupSync.ForgetPasswordCopyOnPromotionAsync(db, user, user.GroupId, groupId, cancellationToken))
                {
                    changed.Add(Auth.DirectoryGroups.DirectoryGroupSync.PasswordCleared);
                }

                user.GroupId = groupId;
            }
        }

        if (body.Has("password"))
        {
            var password = body.Text("password");
            if ((user.IsLocalAccount ? LocalAccount.OnItsPage : UserRules.CheckPassword(password)) is { } error)
            {
                return error;
            }

            if (await Auth.ShipDirectory.ShipMode.FollowsAsync(db, user, cancellationToken))
            {
                return Auth.ShipDirectory.ShipMode.PasswordInShip;
            }

            user.PasswordHash = UserRules.HashPassword(user, password!);
            user.PasswordFromDirectory = false;
            user.RotateSecurityStamp();
            changed.Add("password");
        }

        if (body.Has("register_date"))
        {
            return new AdminError(StatusCodes.Status409Conflict, "Cannot update register date");
        }

        if (body.Has("locked"))
        {
            var locked = body.Flag("locked");
            if (locked && !user.Locked && await UserRules.CheckDisableAsync(db, caller, user, cancellationToken) is { } error)
            {
                return error;
            }

            if (locked && !user.Locked)
            {
                user.RotateSecurityStamp();
            }

            var turned = locked != user.Locked;
            user.Locked = locked;
            changed.Add("locked");
            if (turned)
            {
                await UserFormSave.EndSessionsAsync(db, user, time, changed, cancellationToken);
            }
        }

        body.ReadText("image", changed, value => user.Image = value);
        // plex_token and auth_service are only set by the Plex and 2FA flows themselves, never through this route.
        return null;
    }

    private static async Task<IResult> DeleteAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var caller = CompatCaller.From(http);
        if (caller.Id == id)
        {
            return OrganizrResponse.Error("Cannot delete your own user", StatusCodes.Status409Conflict);
        }

        // Another Admin's or Co-Admin's takes the caller's own confirmation, as changing it does.
        (string? Stamp, AdminError? Error) confirmation = default;
        var person = CompatCaller.IsPerson(http, caller);
        if (person && await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is { GroupId: <= GroupLevels.CoAdmin } target &&
            UserRules.CheckCanManage(caller, target) is null)
        {
            var body = await CompatBody.ReadAsync(http.Request);
            confirmation = await Auth.Oidc.SignInProof.ForApiAsync(http, caller, ConfirmGroup.People, body.Text("code"), body.Text("current_password"), ProofFor, passwordField: "current_password");
            db.ChangeTracker.Clear();
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);
            if (user is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "id not found");
            }

            if (!person && user.GroupId <= GroupLevels.CoAdmin)
            {
                return KeyRefused;
            }

            if (await UserRules.CheckDeleteAsync(db, caller, user, cancellationToken) is { } refused)
            {
                return refused;
            }

            if (user.GroupId <= GroupLevels.CoAdmin &&
                (confirmation.Error ?? await Auth.Oidc.SignInProof.StillAsync(db, caller, confirmation.Stamp, cancellationToken)) is { } notConfirmed)
            {
                return notConfirmed;
            }

            await UserRules.DeleteAsync(db, user, cancellationToken);
            AdminAudit.Add(db, caller, time, "user.delete", AdminAudit.Describe("User", id, user.Username));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "User deleted", statusCode: StatusCodes.Status204NoContent);
    }
}
