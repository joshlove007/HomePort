using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Mail;
using HomePort.Web.Components.Admin.Oidc;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The account page's "Linked sign-ins" section (Components/Portal/LinkedSignInsSection.razor), the only place where
/// people link and unlink their own single sign-on; the admin pages send them here. Both start with confirming it's them
/// (<see cref="SignInProof"/>). A link then goes to the provider with a ticket (<see cref="OidcLinkTickets"/>), comes back
/// here with who signed in there, and is saved after a click on "Link this account". Unlinking follows
/// <see cref="OidcAdminActions.RemoveLinkAsync"/>'s rules. Every POST needs the page's antiforgery token.
/// </summary>
internal static class AccountLinkEndpoints
{
    // Below /account/security, so the page a link continues from has that page's headers.
    public const string LinkPath = Page + "/sign-ins/link";
    public const string SavePath = Page + "/sign-ins/save";
    public const string UnlinkPath = Page + "/sign-ins/unlink";

    /// <summary>The section's id on the page.</summary>
    public const string Anchor = "sign-ins";

    public const string ResultParameter = "signin";
    public const string ProviderParameter = "provider";
    public const string ProblemParameter = "problem";

    /// <summary>Which admin page it came from and goes back to: <see cref="FromSingleSignOn"/> or <see cref="FromShipPeople"/>.</summary>
    public const string AdminParameter = "admin";
    public const string FromSingleSignOn = "1";
    public const string FromShipPeople = "people";

    // What the section shows: a question ...
    public const string AskLink = "link";
    public const string AskUnlink = "unlink";
    public const string Review = "review";

    // ... or how it went.
    public const string LinkedResult = "linked";
    public const string UnlinkedResult = "unlinked";
    public const string LastSignIn = "last";
    public const string LastConfirm = "last-confirm";
    public const string Unavailable = "unavailable";

    /// <summary>The section's place without HomePort's path base, for links that add it themselves.</summary>
    public const string Section = Page + "#" + Anchor;

    private const string Page = "/account/security";

    public static void MapAccountLinkEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(LinkPath, LinkAsync).RequireGroup(GroupLevels.AnySignedIn);
        app.MapPost(SavePath, SaveAsync).RequireGroup(GroupLevels.AnySignedIn);
        app.MapPost(UnlinkPath, UnlinkAsync).RequireGroup(GroupLevels.AnySignedIn);
    }

    /// <summary>The section on the account page, asking (<see cref="AskLink"/>, <see cref="AskUnlink"/>) or with what just happened.</summary>
    public static string PageWith(string pathBase, string? result = null, string? provider = null, string? admin = null, string? problem = null, string? ticket = null) =>
        QueryHelpers.AddQueryString(pathBase + Page, new Dictionary<string, string?>
        {
            [ResultParameter] = result,
            [ProviderParameter] = provider,
            [AdminParameter] = admin,
            [ProblemParameter] = problem,
            [OidcLinkTickets.Parameter] = ticket,
        }.Where(p => p.Value is not null)) + "#" + Anchor;

    /// <summary>
    /// From an admin page to the section, asking to link or unlink; it comes back to <paramref name="from"/>. Always a full
    /// page load: Blazor takes an ordinary link that ends in "#sign-ins" for a jump within the admin page.
    /// </summary>
    public static void Open(NavigationManager navigation, string ask, string provider, string from = FromSingleSignOn) =>
        navigation.NavigateTo(PageWith(new Uri(navigation.BaseUri).AbsolutePath.TrimEnd('/'), ask, provider, from), forceLoad: true);

    /// <summary>
    /// The address of the provider's sign-in for <paramref name="ticket"/>. It asks there which account to use: the browser
    /// may still be signed in as somebody else, and <see cref="AnsweredAsync"/> shows who it was in any case.
    /// </summary>
    public static async Task<string> ToProviderAsync(HttpContext http, OidcPreset preset, OidcProviderSettings provider, string ticket, bool chooseAccount)
    {
        var discovery = await http.RequestServices.GetRequiredService<OidcHttp>()
            .GetDiscoveryAsync(preset.DiscoveryUrlFor(provider) ?? string.Empty, fresh: false, http.RequestAborted);
        var prompt = !chooseAccount ? null
            : discovery.SupportsPrompt("select_account") ? "select_account"
            : discovery.SupportsPrompt("login") ? "login" : null;
        return await OidcFlow.StartAsync(http, preset, provider, null, CurrentUser.From(http).Id, new OidcStartOptions(Prompt: prompt, Retried: !chooseAccount, LinkTicket: ticket));
    }

    /// <summary>
    /// The provider's answer: nothing is linked yet, the account page shows who signed in there and asks. Only for the
    /// session that started it, while its confirmation still holds.
    /// </summary>
    public static async Task<IResult> AnsweredAsync(HttpContext http, string providerId, string providerName, OidcIdentity identity, int userId, OidcPending pending)
    {
        var services = http.RequestServices;
        var ticketId = pending.LinkTicket;
        var db = services.GetRequiredService<HomePortDb>();
        var caller = CurrentUser.From(http);
        if (caller.Id != userId ||
            OidcLinkTickets.AtProvider(services.GetRequiredService<IMemoryCache>(), ticketId, caller.SessionId, providerId) is not { } ticket ||
            await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefaultAsync(http.RequestAborted) != ticket.Stamp)
        {
            throw new OidcSignInException(OidcAccounts.LinkEnded);
        }

        if (await OidcAccounts.LinkProblemAsync(db, providerId, providerName, identity, userId, http.RequestAborted) is { } problem)
        {
            throw new OidcSignInException(problem);
        }

        // Checked once more when it's saved (LinkToAsync): the click comes later.
        if (await ShipMode.IsOnAsync(db, http.RequestAborted))
        {
            await ShipAccountSignIn.CheckLinkAsync(db, providerId, identity, userId, http.RequestAborted);
        }

        return OidcLinkTickets.Answer(ticket, identity, pending.Connection)
            ? Results.Redirect(PageWith(http.Request.PathBase, Review, providerId, ticket: ticketId))
            : throw new OidcSignInException(OidcAccounts.LinkEnded);
    }

    /// <summary>The admin page <paramref name="from"/> names, or null: it comes from the address, so only these count.</summary>
    public static string? AdminPageOf(string? from) => from switch
    {
        FromSingleSignOn => "/admin/oidc",
        FromShipPeople => ShipDirectoryPage.Path,
        _ => null,
    };

    private static async Task<IResult> LinkAsync(HttpContext http, IAntiforgery antiforgery, HomePortDb db, SettingsStore settings, IMemoryCache cache)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var pathBase = http.Request.PathBase;
        var config = await OidcConfig.LoadAsync(settings, http.RequestAborted);
        if (OidcPresets.Find(form[ProviderParameter].ToString()) is not { } preset || !config.IsUsable(preset.Id) ||
            (await ShipMode.IsOnAsync(db, http.RequestAborted) && !(await ShipMode.ProviderIdsAsync(db, http.RequestAborted)).Contains(preset.Id)))
        {
            return Results.Redirect(PageWith(pathBase, Unavailable));
        }

        var admin = AdminPageOf(form[AdminParameter]) is null ? null : form[AdminParameter].ToString();
        var caller = CurrentUser.From(http);
        var (stamp, problem) = await SignInProof.CheckAsync(http, caller, form["code"], form["password"]);
        if (stamp is null)
        {
            return Results.Redirect(PageWith(pathBase, AskLink, preset.Id, admin, ProblemWord(problem)));
        }

        // A form post may only redirect to HomePort (Content-Security-Policy form-action), and the link goes on to the provider.
        var url = QueryHelpers.AddQueryString($"/oidc/{preset.Id}/link", OidcLinkTickets.Parameter, OidcLinkTickets.Issue(cache, caller.SessionId!, stamp, preset.Id, admin));
        var name = preset.NameFor(config.GetProvider(preset.Id));
        return OidcErrors.ContinuePage("Linking your account", "Linking your account", $"Taking you to {name} to sign in…", url, $"Continue to {name}");
    }

    private static async Task<IResult> SaveAsync(HttpContext http, IAntiforgery antiforgery, HomePortDb db, SettingsStore settings, IMemoryCache cache, MailOutbox outbox, TimeProvider time)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var caller = CurrentUser.From(http);
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (OidcLinkTickets.Finish(cache, form[OidcLinkTickets.Parameter], caller.SessionId) is not { Identity: { } identity } ticket)
        {
            return OidcErrors.Page(http, OidcErrors.StateUsed, retry: Section);
        }

        var config = await OidcConfig.LoadAsync(settings, http.RequestAborted);
        if (OidcPresets.Find(ticket.Provider) is not { } preset || !config.IsUsable(preset.Id))
        {
            return Results.Redirect(PageWith(http.Request.PathBase, Unavailable));
        }

        var provider = config.GetProvider(preset.Id);
        if (OidcConnection.IdOf(provider) != ticket.Connection)
        {
            return OidcErrors.Page(http, OidcAccounts.LinkProviderChanged, retry: Section);
        }

        var name = preset.NameFor(provider);
        try
        {
            await OidcAccounts.LinkToAsync(db, preset.Id, name, identity, caller.Id!.Value, ticket.SessionId, ticket.Stamp, time.GetUtcNow().UtcDateTime, http.RequestAborted,
                onLinked: user => LinkedSignIns.Announce(db, outbox, user, name));
        }
        catch (OidcSignInException exception)
        {
            return OidcErrors.Page(http, exception.Message, retry: Section);
        }

        return Results.Redirect(AdminPageOf(ticket.From) is { } page ? http.Request.PathBase + page : PageWith(http.Request.PathBase, LinkedResult, preset.Id));
    }

    private static async Task<IResult> UnlinkAsync(HttpContext http, IAntiforgery antiforgery, HomePortDb db, IServiceScopeFactory scopes)
    {
        if (!await antiforgery.IsRequestValidAsync(http))
        {
            return Results.BadRequest();
        }

        var caller = CurrentUser.From(http);
        var pathBase = http.Request.PathBase;
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var provider = form[ProviderParameter].ToString();
        // Only ever the caller's own link, an Admin's too.
        var linkId = await db.ExternalLogins.Where(l => l.UserId == caller.Id && l.Provider == provider).Select(l => (int?)l.Id).FirstOrDefaultAsync(http.RequestAborted);
        if (linkId is null)
        {
            return Results.Redirect(PageWith(pathBase));
        }

        var admin = AdminPageOf(form[AdminParameter]) is null ? null : form[AdminParameter].ToString();
        var (stamp, problem) = await SignInProof.CheckAsync(http, caller, form["code"], form["password"]);
        if (stamp is null)
        {
            return Results.Redirect(PageWith(pathBase, AskUnlink, provider, admin, ProblemWord(problem)));
        }

        var refused = await OidcAdminActions.RemoveLinkAsync(scopes, caller, linkId.Value, http.RequestAborted, stamp);
        return Results.Redirect(refused is null && AdminPageOf(admin) is { } page ? pathBase + page : refused switch
        {
            null => PageWith(pathBase, UnlinkedResult, provider),
            OidcAdminActions.LastSignInMethod => PageWith(pathBase, LastSignIn, provider),
            // Changed at that very moment: ask again.
            OidcAdminActions.ConfirmFirst => PageWith(pathBase, AskUnlink, provider, admin),
            OidcAdminActions.NotAllowed or OidcAdminActions.NotSsoLink or OidcAdminActions.AdminOnly => PageWith(pathBase, Unavailable, provider),
            _ => PageWith(pathBase, LastConfirm, provider),
        });
    }

    private static string? ProblemWord(SignInProofProblem problem) => problem switch
    {
        SignInProofProblem.WrongCode => "code",
        SignInProofProblem.UsedCode => "used",
        SignInProofProblem.WrongPassword => "password",
        SignInProofProblem.Wait => "wait",
        SignInProofProblem.DirectoryDown => "directory",
        _ => null,
    };
}
