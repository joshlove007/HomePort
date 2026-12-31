using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.AdminApi;
using HomePort.Web.Users.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Users;

/// <summary>
/// <c>/api/admin/v1/users</c> (docs/admin-api.md "People and groups"): the people, with the Users page's own code
/// (<see cref="UserFormSave"/>, <see cref="SessionActions"/>, <see cref="UserSignIns"/>) and its rules. Everything needs
/// the <c>users</c> scope; a token's change to an Admin or Co-Admin, making one, letting a locked or disabled account in
/// again, changing an email address (primary or other), setting a password or resetting two-factor sign-in is High risk.
/// </summary>
internal static class UsersApiEndpoints
{
    /// <summary>
    /// A person as the API shows them. Never their password or two-factor secret: only whether they have one. The ETag
    /// leaves out <see cref="LastLogin"/>, which every sign-in changes.
    /// </summary>
    internal sealed record UserView(
        int Id, string Username, string? DisplayName, string? Email, string? PrincipalName, IReadOnlyList<string> OtherEmails, int Group,
        bool Locked, bool Disabled, string AuthSource, bool HasPassword, bool TwoFactor, DateTime Created, DateTime? LastLogin)
    {
        [JsonIgnore]
        public string ETag => ETags.For(this with { LastLogin = null });

        public static UserView From(User user, bool twoFactor) => new(
            user.Id, user.Username, user.DisplayName, user.Email, user.PrincipalName, user.OtherEmailList(), user.GroupId, user.Locked, user.Disabled,
            user.AuthSource, !string.IsNullOrEmpty(user.PasswordHash), twoFactor, user.Created, user.LastLogin);
    }

    internal sealed record UserList(IReadOnlyList<UserView> Items);

    /// <summary>The body of <c>POST /users</c> and <c>PATCH /users/{id}</c>. A field left out stays as it is.</summary>
    internal sealed class UserBody
    {
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string? Email { get; set; }
        public string? DisplayName { get; set; }
        public string? PrincipalName { get; set; }
        public string[]? OtherEmails { get; set; }
        public JsonElement? Group { get; set; }
        public bool? Locked { get; set; }
        public bool? Disabled { get; set; }

        /// <summary>A signed-in person confirming it's them (<see cref="SignInProof.ForCallAsync"/>); a token never needs it.</summary>
        public string? CurrentPassword { get; set; }

        public string? Code { get; set; }
    }

    internal sealed class PasswordBody
    {
        public string? Password { get; set; }
        public string? CurrentPassword { get; set; }
        public string? Code { get; set; }
    }

    /// <summary>
    /// The optional body of <c>POST /users/{id}/reset-2fa</c>. The route doesn't declare it: with that, a request without a
    /// body (and so without a content type) isn't matched to it.
    /// </summary>
    internal sealed class ProofBody
    {
        public string? CurrentPassword { get; set; }
        public string? Code { get; set; }
    }

    public static void MapUsersAdminApi(this RouteGroupBuilder api)
    {
        var users = api.MapGroup("/users").WithTags("Users");

        users.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.Users)
            .WithName("users.list")
            .WithSummary("Every account, by id")
            .Produces<UserList>();

        users.MapGet("/{id:int}", GetAsync)
            .RequireAdminApi(AgentScopes.Users)
            .WithName("users.get")
            .WithSummary("One account, with its ETag")
            .Produces<UserView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        users.MapGet("/by-name/{name}", GetByNameAsync)
            .RequireAdminApi(AgentScopes.Users)
            .WithName("users.get-by-name")
            .WithSummary("One account by user name (ignoring case), with its ETag")
            .Produces<UserView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // High risk: the new name and address are who the apps behind HomePort, and the directory, take the person to be.
        users.MapPost("/", CreateAsync)
            .RequireAdminApi(AgentScopes.Users, risk: AdminRisk.High)
            .WithName("users.create")
            .Accepts<UserBody>("application/json")
            .WithSummary("Add an account with a HomePort password")
            .Produces<UserView>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        users.MapPatch("/{id:int}", PatchAsync)
            .RequireAdminApi(AgentScopes.Users)
            .WithName("users.update")
            .Accepts<UserBody>("application/json")
            .WithSummary("Change the fields the body gives; takes If-Match")
            .Produces<UserView>()
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);

        users.MapDelete("/{id:int}", DeleteAsync)
            .RequireAdminApi(AgentScopes.Users, risk: AdminRisk.High)
            .WithName("users.delete")
            .WithSummary("Delete an account and what's only theirs; takes If-Match")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        users.MapPut("/{id:int}/password", SetPasswordAsync)
            .RequireAdminApi(AgentScopes.Users, risk: AdminRisk.High)
            .WithName("users.set-password")
            .Accepts<PasswordBody>("application/json")
            .WithSummary("Set a new HomePort password and sign the account out everywhere")
            .Produces(StatusCodes.Status204NoContent);

        users.MapDelete("/{id:int}/sessions", SignOutEverywhereAsync)
            .RequireAdminApi(AgentScopes.Users)
            .WithName("users.sign-out")
            .WithSummary("Sign the account out everywhere")
            .Produces(StatusCodes.Status204NoContent);

        users.MapPost("/{id:int}/reset-2fa", ResetTwoFactorAsync)
            .RequireAdminApi(AgentScopes.Users, GroupLevels.Admin, AdminRisk.High)
            .WithIdempotency(hashBody: false)
            .WithName("users.reset-2fa")
            .WithSummary("Turn off the account's two-factor sign-in, for a lost phone")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> ListAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var users = await call.Db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(cancellationToken);
        var twoFactor = await UserSignIns.WithTwoFactorAsync(call.Db, cancellationToken);
        return TypedResults.Ok(new UserList([.. users.Select(u => UserView.From(u, twoFactor.Contains(u.Id)))]));
    }

    private static Task<IResult> GetAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        AnswerAsync(call, id, cancellationToken);

    private static async Task<IResult> GetByNameAsync(AdminCall call, string name, CancellationToken cancellationToken)
    {
        // The user name column compares without regard to ASCII case (NOCASE), as sign-in does.
        var id = await call.Db.Users.AsNoTracking().Where(u => u.Username == name.Trim()).Select(u => (int?)u.Id).FirstOrDefaultAsync(cancellationToken);
        return id is null ? NotFound.ToProblem() : await AnswerAsync(call, id.Value, cancellationToken);
    }

    private static async Task<IResult> CreateAsync(AdminCall call, HttpRequest request, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<UserBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        var form = new UserForm();
        if (await ApplyAsync(call.Db, body, sent, form, cancellationToken) is { } invalid)
        {
            return invalid;
        }

        form.Username = body.Username ?? string.Empty;
        form.Password = body.Password ?? string.Empty;
        if (!sent.Contains("group"))
        {
            form.GroupId = await DefaultGroupAsync(call.Db, cancellationToken);
        }

        // While sensitive actions are confirmed on the Users page, the transaction below sends them there.
        var needsProof = UserFormSave.NeedsProof(null, form) && await SessionPromotionAsync(call, int.MaxValue, form.GroupId, cancellationToken) is null;
        if (needsProof)
        {
            call = await SignInProof.ForCallAsync(call, request.HttpContext, ConfirmGroup.People, body.Code, body.CurrentPassword, "making someone an Admin or Co-Admin");
        }

        int? created = null;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            // Read under the write lock, so a default changed meanwhile isn't overwritten with the old one.
            if (!sent.Contains("group"))
            {
                form.GroupId = await DefaultGroupAsync(call.Db, cancellationToken);
            }

            if (await SessionPromotionAsync(call, int.MaxValue, form.GroupId, cancellationToken) is { } promotion)
            {
                return promotion;
            }

            if (UserFormSave.NeedsProof(null, form) && await call.ConfirmAsync(ConfirmGroup.People, cancellationToken) is { } changed)
            {
                return changed;
            }

            var lastBefore = await AdminAudit.LastIdAsync(call.Db, cancellationToken);
            if (await UserFormSave.CreateAsync(call.Db, call.Caller, form, call.Time, Components.Admin.PasswordDialog.MinimumLength, cancellationToken) is { } refused)
            {
                return refused;
            }

            await AdminAudit.StampViaAsync(call, lastBefore, cancellationToken);
            created = await call.Db.Users.Where(u => u.Username == form.Username.Trim()).Select(u => (int?)u.Id).FirstOrDefaultAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = await ViewAsync(call, created!.Value, cancellationToken);
        return ETags.With(TypedResults.Created($"{AdminApiEndpoints.BasePath}/users/{view!.Id}", view), view.ETag);
    }

    private static async Task<IResult> PatchAsync(
        AdminCall call, int id, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<UserBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (sent.Contains("password"))
        {
            return ApiBody.Invalid("Set a password with PUT /users/{id}/password.");
        }

        var needsProof = await PatchNeedsProofAsync(call, id, body, sent, cancellationToken);
        if (needsProof)
        {
            call = await SignInProof.ForCallAsync(call, request.HttpContext, ConfirmGroup.People, body.Code, body.CurrentPassword, "changing how an Admin or Co-Admin signs in");
        }

        IResult? unusable = null;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await call.Db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } user)
            {
                return NotFound;
            }

            var before = await ViewAsync(call, id, cancellationToken);
            if (ETags.Mismatch(before!.ETag, ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            var form = UserForm.From(user);
            if (await ApplyAsync(call.Db, body, sent, form, cancellationToken) is { } invalid)
            {
                unusable = invalid;
                return Unusable;
            }

            if (HighRiskChange(call, user, form) is { } high)
            {
                return high;
            }

            if (await SessionPromotionAsync(call, user.GroupId, form.GroupId, cancellationToken) is { } promotion)
            {
                return promotion;
            }

            if (UserFormSave.NeedsProof(user, form) && await call.ConfirmAsync(ConfirmGroup.People, cancellationToken) is { } changed)
            {
                return changed;
            }

            var lastBefore = await AdminAudit.LastIdAsync(call.Db, cancellationToken);
            if (await UserFormSave.UpdateAsync(call.Db, call.Services.GetRequiredService<Mail.MailOutbox>(), call.Caller, id, form, call.Time, cancellationToken) is { } refused)
            {
                return refused;
            }

            await AdminAudit.StampViaAsync(call, lastBefore, cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return unusable ?? error.ToProblem();
        }

        call.Db.ChangeTracker.Clear();
        return await AnswerAsync(call, id, cancellationToken);
    }

    private static async Task<IResult> DeleteAsync(
        AdminCall call, int id, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        (call, var unusable) = await ConfirmForAdminAsync(call, id, request, "deleting an Admin's or Co-Admin's account", cancellationToken);
        if (unusable is not null)
        {
            return unusable;
        }

        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await ViewAsync(call, id, cancellationToken) is not { } view)
            {
                return NotFound;
            }

            if (ETags.Mismatch(view.ETag, ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            return await ForAdminAsync(call, id, cancellationToken) ??
                await StampedAsync(call, () => UserFormSave.DeleteAsync(call.Db, call.Caller, id, call.Time, cancellationToken), cancellationToken);
        }, cancellationToken);
        return error?.ToProblem() ?? TypedResults.NoContent();
    }

    private static async Task<IResult> SetPasswordAsync(AdminCall call, int id, HttpRequest request, CancellationToken cancellationToken)
    {
        var (body, _, problem) = await ApiBody.ReadAsync<PasswordBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (body.Password is not { Length: > 0 } password)
        {
            return ApiBody.Invalid("Send { \"password\": \"...\" }.");
        }

        if (password.Length < Components.Admin.PasswordDialog.MinimumLength)
        {
            return ApiBody.Invalid($"Use a password of at least {Components.Admin.PasswordDialog.MinimumLength} characters.");
        }

        if (await TokenRefusalAsync(call, id, cancellationToken) is { } refused)
        {
            return refused.ToProblem();
        }

        // Their own goes to the account page, whatever they send.
        var isAdmin = call.Caller.Id != id && await UserFormSave.IsAdminAsync(call.Db, id, cancellationToken);
        if (isAdmin)
        {
            call = await SignInProof.ForCallAsync(call, request.HttpContext, ConfirmGroup.People, body.Code, body.CurrentPassword, "setting an Admin's or Co-Admin's password");
        }

        var error = await AdminWrite.RunAsync(call.Db, async () =>
            await ForAdminAsync(call, id, cancellationToken) ??
            await StampedAsync(call, () => UserFormSave.SetPasswordAsync(call.Db, call.Caller, id, password, call.Time, cancellationToken), cancellationToken), cancellationToken);
        return error?.ToProblem() ?? TypedResults.NoContent();
    }

    private static async Task<IResult> SignOutEverywhereAsync(AdminCall call, int id, HttpRequest request, CancellationToken cancellationToken)
    {
        (call, var unusable) = await ConfirmForAdminAsync(call, id, request, "signing out an Admin or Co-Admin", cancellationToken);
        if (unusable is not null)
        {
            return unusable;
        }

        var error = await AdminWrite.RunAsync(call.Db, async () =>
            await call.Db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => (int?)u.GroupId).FirstOrDefaultAsync(cancellationToken) <= GroupLevels.CoAdmin &&
            call.HighRisk("Signing out an Admin or Co-Admin", HighRefusal) is { } high
                ? high
                : await ForAdminAsync(call, id, cancellationToken) ??
                  await StampedAsync(call, () => SessionActions.SignOutEverywhereAsync(call.Db, call.Caller, id, call.Time, cancellationToken), cancellationToken),
            cancellationToken);
        return error?.ToProblem() ?? TypedResults.NoContent();
    }

    private static async Task<IResult> ResetTwoFactorAsync(AdminCall call, int id, HttpRequest request, CancellationToken cancellationToken)
    {
        if (await call.Db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } user)
        {
            return NotFound.ToProblem();
        }

        if (UserRules.CheckCanManage(call.Caller, user) is { } notAllowed)
        {
            return notAllowed.ToProblem();
        }

        if (await TokenRefusalAsync(call, id, cancellationToken) is { } refused)
        {
            return refused.ToProblem();
        }

        (call, var unusable) = await ConfirmForAdminAsync(call, id, request, "resetting an Admin's or Co-Admin's two-factor sign-in", cancellationToken);
        if (unusable is not null)
        {
            return unusable;
        }

        var error = await AdminWrite.RunAsync(call.Db, async () =>
            await ForAdminAsync(call, id, cancellationToken) ??
            await StampedAsync(call, () => UserSignIns.ResetTwoFactorAsync(call.Services, call.Caller, id, cancellationToken), cancellationToken), cancellationToken);
        return error?.ToProblem() ?? TypedResults.NoContent();
    }

    // For a change without a body of its own to another Admin's or Co-Admin's account: a session's person confirms it's them, and
    // the body, if there is one, only carries that. An answer when the body can't be read.
    private static async Task<(AdminCall Call, IResult? Unusable)> ConfirmForAdminAsync(AdminCall call, int id, HttpRequest request, string what, CancellationToken cancellationToken)
    {
        if (call.IsToken || call.Caller.Id == id || await call.Db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { GroupId: <= GroupLevels.CoAdmin } user ||
            UserRules.CheckCanManage(call.Caller, user) is not null)
        {
            return (call, null);
        }

        var body = new ProofBody();
        if (request.ContentLength is not 0 && request.HasJsonContentType())
        {
            (var sent, _, var problem) = await ApiBody.ReadAsync<ProofBody>(request, cancellationToken);
            if (sent is null)
            {
                return (call, problem);
            }

            body = sent;
        }

        return (await SignInProof.ForCallAsync(call, request.HttpContext, ConfirmGroup.People, body.Code, body.CurrentPassword, what), null);
    }

    // Again in the transaction: the account may have become an Admin's meanwhile. Their own is refused by the change itself.
    private static async Task<AdminError?> ForAdminAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        call.Caller.Id != id && await UserFormSave.IsAdminAsync(call.Db, id, cancellationToken) ? await call.ConfirmAsync(ConfirmGroup.People, cancellationToken) : null;

    // Whether the change will need it. What's wrong with the request is for the change itself to say, and promoting someone
    // goes to the Users page while sensitive actions are confirmed there.
    private static async Task<bool> PatchNeedsProofAsync(AdminCall call, int id, UserBody body, HashSet<string> sent, CancellationToken cancellationToken)
    {
        if (call.IsToken || await call.Db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } user ||
            UserRules.CheckCanManage(call.Caller, user) is not null)
        {
            return false;
        }

        var form = UserForm.From(user);
        return await ApplyAsync(call.Db, body, sent, form, cancellationToken) is null && UserFormSave.NeedsProof(user, form) &&
            await SessionPromotionAsync(call, user.GroupId, form.GroupId, cancellationToken) is null;
    }

    /// <summary>
    /// A token never sets the password or resets the two-factor sign-in of the person it belongs to, or of an Admin or
    /// Co-Admin: whoever holds it could sign in as them.
    /// </summary>
    private static async Task<AdminError?> TokenRefusalAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        call.IsToken && (call.Caller.Id == id || await call.Db.Users.AnyAsync(u => u.Id == id && u.GroupId <= GroupLevels.CoAdmin, cancellationToken))
            ? new AdminError(
                StatusCodes.Status403Forbidden,
                "A token can't set the password or reset the two-factor sign-in of its own owner, or of an Admin or Co-Admin. They do it under Account > Security, an Admin on the Users page, or use the admin command on the server.",
                Code: "auth.not-for-tokens")
            : null;

    /// <summary>A person making someone an Admin or Co-Admin through the API: they confirm on the Users page instead.</summary>
    private static async Task<AdminError?> SessionPromotionAsync(AdminCall call, int fromGroupId, int groupId, CancellationToken cancellationToken) =>
        !call.IsToken && call.Via.Kind == AdminVia.Api && await UserFormSave.PromotionNeedsPageAsync(call.Services, fromGroupId, groupId, cancellationToken)
            ? new AdminError(StatusCodes.Status403Forbidden, UserFormSave.PromoteOnUsersPage, Code: "auth.confirm-on-page")
            : null;

    /// <summary>
    /// High-risk parts of a change to <paramref name="user"/> that <paramref name="form"/> makes, for a token: anything about an
    /// Admin or Co-Admin, making one, letting a locked or disabled account sign in again, and renaming an account or changing
    /// its email addresses. Directory sign-in and the apps behind HomePort go by the user name, and password recovery sends to
    /// the primary and other addresses, so either is as good as taking the account over.
    /// </summary>
    private static AdminError? HighRiskChange(AdminCall call, User user, UserForm form) =>
        user.GroupId <= GroupLevels.CoAdmin ? call.HighRisk("Changing an Admin's or Co-Admin's account", HighRefusal)
        : form.GroupId <= GroupLevels.CoAdmin ? call.HighRisk("Making someone an Admin or Co-Admin", HighRefusal)
        : (user.Locked && !form.Locked) || (user.Disabled && !form.Disabled) ? call.HighRisk("Letting a locked or disabled account sign in again", HighRefusal)
        : !string.Equals(form.Username.Trim(), user.Username, StringComparison.Ordinal) ? call.HighRisk("Renaming an account", HighRefusal)
        : !UserRules.SameIdentifier(Trimmed(user.Email), Trimmed(form.Email)) ? call.HighRisk("Changing an account's email address", HighRefusal)
        : OtherEmailChanges.Differ(user, form.OtherEmailList()) ? call.HighRisk("Changing an account's other email addresses", HighRefusal)
        : null;

    /// <summary>A group given as its level or its stored name (ignoring ASCII case, as group names are unique); the gate's own aliases don't apply to people.</summary>
    private static int? GroupLevel(JsonElement value, IEnumerable<(int Id, string Name)> groups) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt32(out var number) => number,
        JsonValueKind.String => groups.Where(g => UserRules.SameIdentifier(g.Name, value.GetString()!.Trim())).Select(g => (int?)g.Id).FirstOrDefault(),
        _ => null,
    };

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Runs shared code that audits without a Via, then gives its entries this call's Via.</summary>
    private static async Task<AdminError?> StampedAsync(AdminCall call, Func<Task<AdminError?>> change, CancellationToken cancellationToken)
    {
        var lastBefore = await AdminAudit.LastIdAsync(call.Db, cancellationToken);
        if (await change() is { } refused)
        {
            return refused;
        }

        await AdminAudit.StampViaAsync(call, lastBefore, cancellationToken);
        return null;
    }

    /// <summary>Copies the fields that were sent onto <paramref name="form"/>; a <c>422</c> when one can't be read.</summary>
    private static async Task<IResult?> ApplyAsync(HomePortDb db, UserBody body, HashSet<string> sent, UserForm form, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (sent.Contains("username"))
        {
            form.Username = body.Username ?? string.Empty;
        }

        if (sent.Contains("email"))
        {
            form.Email = body.Email;
        }

        if (sent.Contains("displayName"))
        {
            form.DisplayName = body.DisplayName;
        }

        if (sent.Contains("principalName"))
        {
            form.PrincipalName = body.PrincipalName;
        }

        if (sent.Contains("otherEmails"))
        {
            form.OtherEmails = string.Join('\n', body.OtherEmails ?? []);
        }

        if (sent.Contains("locked"))
        {
            if (body.Locked is { } locked)
            {
                form.Locked = locked;
            }
            else
            {
                errors["locked"] = ["locked is true or false."];
            }
        }

        if (sent.Contains("disabled"))
        {
            if (body.Disabled is { } disabled)
            {
                form.Disabled = disabled;
            }
            else
            {
                errors["disabled"] = ["disabled is true or false."];
            }
        }

        if (sent.Contains("group"))
        {
            var groups = (await db.Groups.AsNoTracking().OrderBy(g => g.Id).Select(g => new { g.Id, g.Name }).ToListAsync(cancellationToken))
                .Select(g => (g.Id, g.Name)).ToList();
            if (body.Group is { } element && GroupLevel(element, groups) is >= 0 and <= GroupLevels.Max and var id)
            {
                form.GroupId = id;
            }
            else
            {
                errors["group"] = [$"group is a group's level (0 to {GroupLevels.Max}) or its name."];
            }
        }

        return errors.Count > 0 ? ApiBody.Invalid("Some fields can't be used; see errors.", errors) : null;
    }

    private static async Task<int> DefaultGroupAsync(HomePortDb db, CancellationToken cancellationToken) =>
        await db.Groups.AsNoTracking().Where(g => g.IsDefault).Select(g => (int?)g.Id).FirstOrDefaultAsync(cancellationToken) ?? GroupLevels.User;

    private static async Task<IResult> AnswerAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        await ViewAsync(call, id, cancellationToken) is { } view ? ETags.With(TypedResults.Ok(view), view.ETag) : NotFound.ToProblem();

    private static async Task<UserView?> ViewAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (await call.Db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } user)
        {
            return null;
        }

        var twoFactor = (await UserSignIns.WithTwoFactorAsync(call.Db, cancellationToken)).Contains(id);
        return UserView.From(user, twoFactor);
    }

    private const string HighRefusal = "This change is High risk: it needs a token with admin:high, or a person on the Users page.";

    private static readonly AdminError Unusable = new(StatusCodes.Status422UnprocessableEntity, "Some fields can't be used; see errors.");

    private static readonly AdminError NotFound = new(StatusCodes.Status404NotFound, "There's no account with that id.", Code: "user.not-found");
}
