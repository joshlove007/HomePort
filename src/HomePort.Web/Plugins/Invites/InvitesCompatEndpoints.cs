using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Compat;
using HomePort.Web.Mail;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Invites;

/// <summary>
/// Organizr's Invites routes under <c>/api/v2/plugins/invites</c> (docs/spec/api/index.md, "plugin:invites"). The spec
/// gives no shapes, so rows use the <c>invites</c> table's column names (docs/spec/data-model.md) plus a few of
/// HomePort's own. Differences: <c>code</c> is always null in lists (only a hash is stored; the code is in the create
/// answer once), <c>ip</c> is never kept, and redeeming creates a HomePort account instead of a Plex or Emby share.
/// </summary>
internal static class InvitesCompatEndpoints
{
    public static void MapInvitesCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/plugins/invites/settings", SettingsAsync).RequireCompatGroup(GroupLevels.CoAdmin);

        var plugin = api.MapGroup("/plugins/invites").RequirePlugin(async http =>
            (await InviteRules.ReadSettingsAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted)).Enabled);
        plugin.MapGet("", ListAsync);
        plugin.MapPost("", CreateAsync).RequireCompatFormKey();
        plugin.MapGet("/{code}", VerifyAsync);
        plugin.MapPost("/{code}", RedeemAsync).RequireCompatFormKey();
        plugin.MapDelete("/{code}", DeleteAsync).RequireSameOrigin();
    }

    private static async Task<IResult> SettingsAsync(HttpContext http, HomePortDb db, SettingsStore store)
    {
        var settings = await InviteRules.ReadSettingsAsync(store, http.RequestAborted);
        var groups = await PluginCompat.GroupOptionsAsync(db, http.RequestAborted);
        return PluginCompat.Form(
            PluginCompat.GroupSelect("INVITES-Auth-include", "Minimum group to make invites", settings.ManageGroupId, groups),
            PluginCompat.Number("INVITES-maximum-invites", "Unused invites per person (0 is no limit)", settings.MaximumInvites),
            PluginCompat.Switch("INVITES-allow-delete-include", "People may delete their own invites", settings.AllowDelete));
    }

    private static async Task<IResult> ListAsync(HttpContext http, HomePortDb db, SettingsStore store, TimeProvider time)
    {
        var caller = CompatCaller.From(http);
        if (!InviteRules.CanManage(await InviteRules.ReadSettingsAsync(store, http.RequestAborted), caller))
        {
            return OrganizrResponse.NotAuthorized();
        }

        var now = time.GetUtcNow().UtcDateTime;
        var invites = await InviteRules.Visible(db, caller).AsNoTracking().OrderByDescending(i => i.Id).ToListAsync(http.RequestAborted);
        return OrganizrResponse.Success(invites.Select(invite => Row(invite, now)).ToList());
    }

    private static readonly string[] CreateNumbers = ["group_id", "days", "uses"];

    private static readonly string[] CreateFields = ["username", "email", "sendEmail", .. CreateNumbers];

    private static async Task<IResult> CreateAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var body = await CompatBody.ReadFieldsAsync(http.Request, CreateFields);
        // Empty is the same as not sent. Anything else that isn't a number is refused, as in the other routes.
        if (CreateNumbers.FirstOrDefault(key => !string.IsNullOrWhiteSpace(body.Text(key)) && !body.TryInt(key, out _)) is { } invalid)
        {
            return AdminError.Invalid(invalid).ToCompatResult();
        }

        var caller = CompatCaller.From(http);
        var email = body.Text("email");
        bool sendEmail;
        if (body.Has("sendEmail"))
        {
            sendEmail = body.Flag("sendEmail");
        }
        else
        {
            // Organizr emails the invite when it has an address; HomePort does too, when email is set up.
            sendEmail = !string.IsNullOrWhiteSpace(email) && await http.RequestServices.GetRequiredService<Mailer>().CanSendLinksAsync(http.RequestAborted);
        }

        var request = new InviteRequest(
            body.Text("username"),
            email,
            body.TryInt("group_id", out var group) ? group : null,
            body.TryInt("days", out var days) ? days : null,
            body.TryInt("uses", out var uses) ? uses : null,
            sendEmail);
        NewInvite? created = null;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            (created, var failure) = await InviteRules.CreateAsync(http.RequestServices, caller, request, http.RequestAborted);
            return failure;
        }, http.RequestAborted);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        InviteRules.QueueMail(http.RequestServices, created!.Mail);
        var row = Row(created.Invite, time.GetUtcNow().UtcDateTime);
        row["code"] = created.Code;
        return OrganizrResponse.Success(row, "Invite created");
    }

    private static async Task<IResult> VerifyAsync(HttpContext http, string code)
    {
        var (result, _) = await InviteRules.CheckAsync(http, code);
        return result switch
        {
            RedeemResult.Created => OrganizrResponse.Success(true, "Invite code is valid"),
            RedeemResult.Limited => TooMany(),
            RedeemResult.NotOffered => OrganizrResponse.Error("Invites can't be used while sign-in uses the directory only", StatusCodes.Status409Conflict),
            _ => OrganizrResponse.Error("Invite code is invalid", StatusCodes.Status404NotFound),
        };
    }

    private static async Task<IResult> RedeemAsync(HttpContext http, string code)
    {
        var body = await CompatBody.ReadAsync(http.Request);
        var password = body.Text("password");
        var form = new RedeemForm(code, body.Text("username"), body.Text("email"), password, body.Has("passwordConfirm") ? body.Text("passwordConfirm") : password);
        var (result, user) = await InviteRules.RedeemAsync(http, form, checkOrigin: false);
        return result switch
        {
            RedeemResult.Created => OrganizrResponse.Success(new { username = user!.Username }, "Account created"),
            RedeemResult.Limited => TooMany(),
            RedeemResult.InvalidCode => OrganizrResponse.Error("Invite code is invalid", StatusCodes.Status404NotFound),
            RedeemResult.NotOffered => OrganizrResponse.Error("Invites can't be used while sign-in uses the directory only", StatusCodes.Status409Conflict),
            RedeemResult.UsernameTaken => OrganizrResponse.Error("Username taken", StatusCodes.Status409Conflict),
            RedeemResult.EmailTaken => OrganizrResponse.Error("Email taken", StatusCodes.Status409Conflict),
            RedeemResult.BadUsername => OrganizrResponse.Error("Username is invalid", StatusCodes.Status422UnprocessableEntity),
            RedeemResult.BadEmail => OrganizrResponse.Error("Email is invalid", StatusCodes.Status422UnprocessableEntity),
            RedeemResult.Mismatch => OrganizrResponse.Error("Passwords do not match", StatusCodes.Status422UnprocessableEntity),
            _ => OrganizrResponse.Error("Password is too short or too long", StatusCodes.Status422UnprocessableEntity),
        };
    }

    /// <summary>Deletes by row id (what the list shows) or by the code itself.</summary>
    private static async Task<IResult> DeleteAsync(HttpContext http, string code, HomePortDb db, SettingsStore store, TimeProvider time)
    {
        var caller = CompatCaller.From(http);
        var settings = await InviteRules.ReadSettingsAsync(store, http.RequestAborted);
        if (!InviteRules.CanManage(settings, caller))
        {
            return OrganizrResponse.NotAuthorized();
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            Invite? invite;
            if (int.TryParse(code, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
            {
                invite = await InviteRules.Visible(db, caller).FirstOrDefaultAsync(i => i.Id == id, http.RequestAborted);
            }
            else
            {
                var hash = Invite.HashOf(code);
                invite = await InviteRules.Visible(db, caller).FirstOrDefaultAsync(i => i.CodeHash == hash, http.RequestAborted);
            }

            return invite is null
                ? new AdminError(StatusCodes.Status404NotFound, "Invite not found")
                : await InviteRules.DeleteAsync(db, settings, caller, time, invite, http.RequestAborted);
        }, http.RequestAborted);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(null, "Invite deleted", StatusCodes.Status204NoContent);
    }

    private static IResult TooMany() => OrganizrResponse.Error("Too many attempts. Try again later", StatusCodes.Status429TooManyRequests);

    private static Dictionary<string, object?> Row(Invite invite, DateTime now) => new()
    {
        ["id"] = invite.Id,
        ["code"] = null,
        ["date"] = PluginCompat.Date(invite.Created),
        ["email"] = invite.Email,
        ["username"] = invite.Name,
        ["dateused"] = PluginCompat.Date(invite.LastUsed),
        ["usedby"] = invite.LastUsedBy,
        ["ip"] = null,
        ["valid"] = invite.IsUsedUp || invite.IsExpired(now) ? "No" : "Yes",
        ["type"] = invite.Type,
        ["invitedby"] = invite.CreatedByName,
        ["group_id"] = invite.GroupId,
        ["uses"] = invite.UseCount,
        ["max_uses"] = invite.MaxUses,
        ["expires"] = PluginCompat.Date(invite.Expires),
    };
}
