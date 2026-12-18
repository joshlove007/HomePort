using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// The placeholders substituted in tab URLs when tabs are shown to someone (docs/spec/api/tabs.md, "URL variables").
/// Unlike Organizr, <c>{username_lower}</c> really is lower case.
/// </summary>
internal sealed record TabUrlVariables(string Domain, string Username, string Email, string GroupName, int GroupId, string Komga)
{
    public const string KomgaCookie = "komga_token";

    /// <summary>The values for the caller of <paramref name="http"/>.</summary>
    public static async Task<TabUrlVariables> ForAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        var caller = Auth.CurrentUser.From(http);
        var email = caller.Id is { } id
            ? await db.Users.Where(u => u.Id == id).Select(u => u.Email).FirstOrDefaultAsync(cancellationToken)
            : null;
        var groupName = await db.Groups.Where(g => g.Id == caller.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken);
        return new TabUrlVariables(
            http.Request.Host.Value ?? string.Empty,
            caller.Username ?? string.Empty,
            email ?? string.Empty,
            groupName ?? string.Empty,
            caller.GroupId,
            http.Request.Cookies[KomgaCookie] ?? string.Empty);
    }

    public string? Apply(string? url) =>
        string.IsNullOrEmpty(url) || !url.Contains('{', StringComparison.Ordinal)
            ? url
            : url.Replace("{domain}", Domain, StringComparison.Ordinal)
                .Replace("{username_lower}", Username.ToLowerInvariant(), StringComparison.Ordinal)
                .Replace("{username}", Username, StringComparison.Ordinal)
                .Replace("{email}", Email, StringComparison.Ordinal)
                .Replace("{group_id}", GroupId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{group}", GroupName, StringComparison.Ordinal)
                .Replace("{komga}", Komga, StringComparison.Ordinal);
}
