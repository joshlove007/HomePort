using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Antiforgery;

namespace HomePort.Web.Announcements;

/// <summary>
/// Closing an announcement from the portal's banner (<c>Components/Portal/AnnouncementBanner.razor</c>): a form post
/// with an antiforgery token. <c>js/announcements.js</c> sends it with <see cref="FetchHeader"/> and gets 204; without
/// script the browser posts the form and is sent back to the page it was on.
/// </summary>
internal static class AnnouncementEndpoints
{
    public const string FetchHeader = "X-HomePort-Fetch";
    public const string ReturnField = "return";

    public static string DismissPath(int id) => $"/announcements/{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}/dismiss";

    public static void MapAnnouncementEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost("/announcements/{id:int}/dismiss", DismissAsync).RequireGroup(GroupLevels.AnySignedIn);

    private static async Task<IResult> DismissAsync(int id, HttpContext http, IAntiforgery antiforgery, HomePortDb db, TimeProvider time)
    {
        if (!http.Request.HasFormContentType || !await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var dismissed = await AnnouncementRules.DismissAsync(db, CurrentUser.From(http), id, time.GetUtcNow().UtcDateTime, http.RequestAborted);
        if (http.Request.Headers.ContainsKey(FetchHeader))
        {
            return dismissed ? Results.NoContent() : Results.NotFound();
        }

        var back = (await http.Request.ReadFormAsync(http.RequestAborted))[ReturnField].ToString();
        return Results.Redirect(back.Length is > 0 and <= 2000 && ReturnUrls.IsLocalPath(back) ? back : "/");
    }
}
