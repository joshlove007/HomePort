using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Components.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Components.Portal;

/// <summary>
/// People in the quick switcher (Ctrl+K), for Co-Admins and up: the accounts Admin &gt; Users lists, found by the same
/// fields. Only from HomePort's own database, so typing never asks SHIP or a directory. Anybody else gets the same refusal
/// whatever they ask, before anything is read about people.
/// </summary>
internal static class PeopleSearch
{
    public const string Path = "/api/admin/people/search";

    public const int MinLength = 2;

    public const int MaxLength = 100;

    public const int MaxResults = 8;

    internal sealed record Question(string? Query);

    /// <param name="Starts">A name, or a word in one, starts with what was typed: js/palette.js puts them before pages that only contain it.</param>
    internal sealed record Hit(string Name, string? Detail, string Href, bool Starts);

    /// <summary>Where a hit leads: the Users page, which opens that person over its list.</summary>
    public static string Href(int userId) => $"/admin/users?person={userId}";

    // A POST, so what's typed (names, email addresses) stays out of addresses and the logs that keep them.
    public static void Map(IEndpointRouteBuilder app) => app.MapPost(Path, SearchAsync).RequireGroup(GroupLevels.CoAdmin);

    private static async Task<IResult> SearchAsync(Question question, HttpContext http, HomePortDb db, TimeProvider time, CancellationToken cancellationToken)
    {
        // Their rights now, not those the page was opened with.
        if (!CompatFormKey.IsSameOrigin(http.Request) ||
            await AdminPage.ResolveCallerAsync(db, CurrentUser.From(http), time.GetUtcNow().UtcDateTime, cancellationToken) is null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { people = await FindAsync(db, question.Query, cancellationToken) });
    }

    internal static async Task<IReadOnlyList<Hit>> FindAsync(HomePortDb db, string? query, CancellationToken cancellationToken)
    {
        var wanted = query?.Trim() ?? string.Empty;
        if (wanted.Length is < MinLength or > MaxLength)
        {
            return [];
        }

        var people = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Username, u.DisplayName, u.Email }).ToListAsync(cancellationToken);
        return
        [
            .. people.Select(p => (Person: p, Rank: Rank(wanted, p.DisplayName, p.Username, p.Email)))
                .Where(p => p.Rank > 0)
                .OrderBy(p => p.Rank).ThenBy(p => string.IsNullOrWhiteSpace(p.Person.DisplayName) ? p.Person.Username : p.Person.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Person.Id)
                .Take(MaxResults)
                .Select(p => string.IsNullOrWhiteSpace(p.Person.DisplayName)
                    ? new Hit(p.Person.Username, p.Person.Email, Href(p.Person.Id), p.Rank <= 2)
                    : new Hit(p.Person.DisplayName, p.Person.Username, Href(p.Person.Id), p.Rank <= 2)),
        ];
    }

    // Lower is better, 0 is no match: the start of a name, the start of a word in one, anywhere in one, then the email address.
    private static int Rank(string wanted, string? displayName, string username, string? email)
    {
        string[] names = [displayName ?? string.Empty, username];
        return names.Any(n => At(n, wanted) == 0) ? 1
            : names.Any(n => n.Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries).Any(word => At(word, wanted) == 0)) ? 2
            : names.Any(n => At(n, wanted) > 0) ? 3
            : email is not null && At(email, wanted) >= 0 ? 4
            : 0;
    }

    // "jose" finds José, as the switcher's own rows do.
    private static int At(string text, string wanted) =>
        System.Globalization.CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, wanted,
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace);
}
