using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.Requests;

/// <summary>
/// An account in Seerr or Ombi, as far as matching it to a HomePort user goes. <see cref="Key"/> is the app's id for it.
/// <see cref="Email"/> and <see cref="Names"/> must be values the app's own users can't set for themselves (else anyone
/// could claim someone else's account): leave out whatever the app lets them edit.
/// </summary>
internal sealed record RequestAccount(string Key, string? Email, IReadOnlyList<string> Names);

/// <summary>
/// Who is asking the request widgets for something. Co-Admins and Admins (and the API key) manage requests and see
/// everyone's; everybody else is only matched to their own account in the app by names HomePort vouches for
/// (<see cref="User.IdentifiersTrusted"/>: set by the directory, the importer, an Admin or an identity provider),
/// never by a name they typed in themselves, against names the app's users can't change either. No trusted names
/// means no account: such a caller sees no one's requests when the list is limited to their own and can't request.
/// </summary>
internal sealed record RequestCaller(CurrentUser User, string? Username, string? Email)
{
    public int GroupId => User.GroupId;

    public bool IsManager => GroupLevels.Allows(GroupId, GroupLevels.CoAdmin);

    /// <summary>The caller as a compat route (<paramref name="compat"/>: the API key counts as an Admin) or HomePort's own routes see them.</summary>
    public static async Task<RequestCaller> FromAsync(HttpContext http, bool compat, CancellationToken cancellationToken)
    {
        var caller = compat ? CompatCaller.From(http) : CurrentUser.From(http);
        if (caller.Id is not { } id)
        {
            return new RequestCaller(caller, null, null);
        }

        var user = await http.RequestServices.GetRequiredService<HomePortDb>().Users.AsNoTracking()
            .Where(u => u.Id == id)
            .Select(u => new { u.Username, u.Email, u.IdentifiersTrusted })
            .FirstOrDefaultAsync(cancellationToken);
        return user is { IdentifiersTrusted: true }
            ? new RequestCaller(caller, user.Username, string.IsNullOrWhiteSpace(user.Email) || OwnWaters.Identity.User.IsReservedEmail(user.Email) ? null : user.Email.Trim())
            : new RequestCaller(caller, null, null);
    }

    /// <summary>
    /// The caller's own account among <paramref name="accounts"/>: the one with their email, else the one signing in with
    /// their user name. Null when there's none, or more than one (an ambiguous match is no match).
    /// </summary>
    public RequestAccount? Match(IEnumerable<RequestAccount> accounts)
    {
        var all = accounts.ToList();
        if (Email is not null)
        {
            var byEmail = all.Where(a => string.Equals(a.Email?.Trim(), Email, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byEmail.Count > 0)
            {
                return byEmail.Count == 1 ? byEmail[0] : null;
            }
        }

        if (Username is null)
        {
            return null;
        }

        var byName = all.Where(a => a.Names.Any(name => string.Equals(name.Trim(), Username, StringComparison.OrdinalIgnoreCase))).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }

    /// <summary>Records a change made through a request widget (<c>homepage.request.&lt;verb&gt;</c>) in the audit log.</summary>
    public async Task AuditAsync(HttpContext http, string verb, string detail)
    {
        var services = http.RequestServices;
        var db = services.GetRequiredService<HomePortDb>();
        AdminAudit.Add(db, User, services.GetRequiredService<TimeProvider>(), $"homepage.request.{verb}", detail);
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
