using HomePort.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The account page's "Linked sign-ins" section (Components/Portal/LinkedSignInsSection.razor): people link and unlink
/// their own single sign-on. A link starts with the same ticket as on the admin page (<see cref="OidcLinkTickets"/>), and
/// unlinking follows <see cref="OidcAdminActions.RemoveLinkAsync"/>'s rules. Both POSTs need the page's antiforgery token.
/// </summary>
internal static class AccountLinkEndpoints
{
    // Below /account/security, so the page a link continues from has that page's headers.
    public const string LinkPath = Page + "/sign-ins/link";
    public const string UnlinkPath = Page + "/sign-ins/unlink";

    /// <summary>The section's id on the page.</summary>
    public const string Anchor = "sign-ins";

    public const string ResultParameter = "signin";
    public const string ProviderParameter = "provider";

    public const string LinkedResult = "linked";
    public const string UnlinkedResult = "unlinked";
    public const string Confirm = "confirm";
    public const string WrongCode = "code";
    public const string LastSignIn = "last";
    public const string LastConfirm = "last-confirm";
    public const string Unavailable = "unavailable";

    /// <summary>The section's place without HomePort's path base, for links that add it themselves.</summary>
    public const string Section = Page + "#" + Anchor;

    private const string Page = "/account/security";

    public static void MapAccountLinkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(LinkPath, LinkAsync).RequireGroup(GroupLevels.AnySignedIn);
        app.MapPost(UnlinkPath, UnlinkAsync).RequireGroup(GroupLevels.AnySignedIn);
    }

    /// <summary>The section on the account page, with what just happened.</summary>
    public static string PageWith(HttpContext http, string? result = null, string? provider = null)
    {
        var page = http.Request.PathBase + Page;
        if (result is not null)
        {
            page = QueryHelpers.AddQueryString(page, ResultParameter, result);
        }

        return (provider is null ? page : QueryHelpers.AddQueryString(page, ProviderParameter, provider)) + "#" + Anchor;
    }

    private static async Task<IResult> LinkAsync(HttpContext http, IAntiforgery antiforgery, SettingsStore settings, IServiceScopeFactory scopes)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var config = await OidcConfig.LoadAsync(settings, http.RequestAborted);
        if (OidcPresets.Find(form[ProviderParameter].ToString()) is not { } preset || !config.IsUsable(preset.Id))
        {
            return Results.Redirect(PageWith(http, Unavailable));
        }

        var code = form["code"].ToString();
        var (url, _) = await OidcLinkTickets.StartAsync(
            scopes, CurrentUser.From(http), preset.Id, code, PageWith(http, LinkedResult, preset.Id), http.RequestAborted);
        if (url is null)
        {
            return Results.Redirect(PageWith(http, string.IsNullOrWhiteSpace(code) ? Confirm : WrongCode, preset.Id));
        }

        // A form post may only redirect to HomePort (Content-Security-Policy form-action), and the link goes on to the provider.
        var name = preset.NameFor(config.GetProvider(preset.Id));
        return OidcErrors.ContinuePage("Linking your account", "Linking your account", $"Taking you to {name} to sign in…", url, $"Continue to {name}");
    }

    private static async Task<IResult> UnlinkAsync(HttpContext http, IAntiforgery antiforgery, HomePortDb db, IServiceScopeFactory scopes)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var caller = CurrentUser.From(http);
        var provider = (await http.Request.ReadFormAsync(http.RequestAborted))[ProviderParameter].ToString();
        // Only ever the caller's own link, an Admin's too.
        var linkId = await db.ExternalLogins.Where(l => l.UserId == caller.Id && l.Provider == provider).Select(l => (int?)l.Id).FirstOrDefaultAsync(http.RequestAborted);
        if (linkId is null)
        {
            return Results.Redirect(PageWith(http));
        }

        var refused = await OidcAdminActions.RemoveLinkAsync(scopes, caller, linkId.Value, http.RequestAborted);
        return Results.Redirect(PageWith(http, refused switch
        {
            null => UnlinkedResult,
            OidcAdminActions.LastSignInMethod => LastSignIn,
            OidcAdminActions.NotAllowed or OidcAdminActions.NotSsoLink or OidcAdminActions.AdminOnly => Unavailable,
            _ => LastConfirm,
        }, provider));
    }
}
