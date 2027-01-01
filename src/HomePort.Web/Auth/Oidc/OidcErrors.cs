using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Components.Layout;
using HomePort.Web.Dock;
using OwnWaters.UI.SignIn;

namespace HomePort.Web.Auth.Oidc;

/// <summary>A sign-in that can't go on. <see cref="Exception.Message"/> is shown to the person signing in, so it never holds secrets.</summary>
internal class OidcSignInException(string message) : Exception(message)
{
    public OidcSignInException(OidcProblem problem, string? providerSaid) : this(problem.Message) =>
        (ForAdmins, StopsEverybody, ProviderSaid) = (problem.ForAdmins, problem.StopsEverybody, providerSaid);

    /// <summary>What an Admin can do about it, under the message.</summary>
    public string? ForAdmins { get; init; }

    /// <summary>The provider's own words (<see cref="OidcErrors.ForLog"/>), for the log only.</summary>
    public string? ProviderSaid { get; init; }

    /// <summary>Where to set up what's missing: an address HomePort has saved, never one from the request.</summary>
    public OidcPageLink? SetUp { get; init; }

    /// <summary>The path on HomePort that starts this sign-in again, when that's more use than the sign-in page.</summary>
    public string? SignInAgain { get; init; }

    /// <summary>Nobody gets in with the provider right now. While HomePort follows SHIP, the page offers the Local account then.</summary>
    public bool StopsEverybody { get; init; }

    public string LogText => string.IsNullOrEmpty(ProviderSaid) ? Message : $"{Message} (The provider sent: {ProviderSaid})";
}

/// <summary>A message for the person signing in, and what an Admin can do about it.</summary>
/// <param name="StopsEverybody">It isn't about this person: nobody gets in with the provider until it's over or fixed.</param>
internal sealed record OidcProblem(string Message, string? ForAdmins = null, bool StopsEverybody = false);

/// <summary>A link on the page a failed sign-in ends on.</summary>
internal sealed record OidcPageLink(string Url, string Text);

/// <summary>The identity provider (or Microsoft Graph) couldn't be reached or didn't answer usefully: worth trying again later.</summary>
internal sealed class OidcProviderUnreachableException : OidcSignInException
{
    public OidcProviderUnreachableException(string message) : base(message) => StopsEverybody = true;

    public OidcProviderUnreachableException(OidcProblem problem, string? providerSaid) : base(problem, providerSaid) => StopsEverybody = true;
}

/// <summary>Readable messages for what identity providers send back, and the page that shows them.</summary>
internal static partial class OidcErrors
{
    public const string MissingCodeOrState = "Missing code or state parameter";
    public const string StateUsed = "This sign-in was already used or your session ended. Please start again.";
    public const string StateExpired = "Signing in took longer than 10 minutes. Please start again.";
    public const string StateInvalid = "Invalid or expired state parameter";
    public const string TooManySignIns = "Too many sign-ins are in progress right now. Try again in a few minutes.";
    public const string InvalidNonce = "Invalid nonce";
    public const string NoUserInfo = "Failed to get user information";
    public const string CannotLink = "Failed to create or link user";

    /// <summary>A provider HomePort can't name, at the start of a sentence.</summary>
    public const string Unnamed = "The identity provider";

    /// <summary>What to say about an <c>error</c> the identity provider sent to the callback.</summary>
    /// <param name="description">
    /// Microsoft Entra's, for a sign-in this browser started; null for anybody else. It comes from the address, so it never
    /// gets on the page: only the codes in it that HomePort knows count.
    /// </param>
    /// <param name="provider">What the provider is called, for the start of a sentence too.</param>
    /// <param name="ship">It's SHIP, which says "temporarily unavailable" when its directory doesn't answer.</param>
    public static OidcProblem ForAuthorizeError(string error, string? description, string provider, bool ship = false) => error switch
    {
        _ when HasCode(description, 65001) =>
            new("The app registration needs consent before you can sign in. An admin has to grant consent for its permissions in Microsoft Entra ID."),
        _ when HasCode(description, 50105) =>
            new("Your account isn't assigned to HomePort's app registration. Ask an admin to assign you to it."),
        _ when HasCode(description, 7000222) => new(ClientSecretExpired, StopsEverybody: true),
        _ when provider == Unnamed && Explain(error, provider, ship) is var problem =>
            problem with { Message = MidSentence(problem.Message), ForAdmins = problem.ForAdmins is null ? null : MidSentence(problem.ForAdmins) },
        _ => Explain(error, provider, ship),
    };

    /// <summary>What to say about an error answer from the token endpoint.</summary>
    public static OidcProblem ForTokenError(string? error, string? description, IReadOnlyCollection<long> codes, bool usesCertificate, string provider)
    {
        if (codes.Contains(7000222) || HasCode(description, 7000222))
        {
            return new(ClientSecretExpired, StopsEverybody: true);
        }

        if (codes.Contains(700027) || HasCode(description, 700027))
        {
            return new($"{provider} didn't accept HomePort's certificate. Upload the certificate from HomePort's single sign-on settings to the app registration.", StopsEverybody: true);
        }

        if (codes.Contains(7000215) || HasCode(description, 7000215) || error == "invalid_client")
        {
            return new(usesCertificate
                ? $"{provider} rejected HomePort's client ID or certificate. Check the client ID and that the certificate is uploaded to the app registration."
                : $"{provider} rejected HomePort's client ID or secret. Check them in the single sign-on settings.", StopsEverybody: true);
        }

        // No error code at all is a maintenance or proxy page, not the provider's verdict.
        return Explain(string.IsNullOrEmpty(error) ? "server_error" : error, provider, ship: false);
    }

    /// <summary>The standard error codes of OAuth 2.0 (RFC 6749) and OpenID Connect (Core 3.1.2.6), in words that say what to do.</summary>
    private static OidcProblem Explain(string error, string provider, bool ship) => error switch
    {
        "temporarily_unavailable" when ship => new(
            $"{provider} can't reach the directory right now. Try again in a moment.",
            $"Check that the directory is running and that {provider} can reach it.",
            StopsEverybody: true),
        "temporarily_unavailable" => new(
            $"{provider} is too busy or down for maintenance right now. Try again in a moment.",
            $"If it goes on, check {provider} itself.",
            StopsEverybody: true),
        "server_error" => new(
            $"{provider} had a problem on its side, so you aren't signed in. Try again in a moment.",
            $"If it goes on, look in {provider}'s own log.",
            StopsEverybody: true),
        "access_denied" => new(
            "Sign-in was cancelled or denied. Try again, and if it happens again, ask an Admin whether your account may use HomePort.",
            $"Check in {provider} that this person may use HomePort."),
        "login_required" => new(
            $"{provider} needs you to sign in there first. Try again, and sign in when {provider} asks.",
            $"If it keeps happening, check that the browser keeps {provider}'s cookies."),
        "interaction_required" => new(
            $"{provider} needs something from you first, such as a new password or a second sign-in step. Sign in to {provider} itself, do what it asks there, then try again.",
            $"Check in {provider} what this person's account still has to do."),
        "account_selection_required" => new(
            $"{provider} needs to know which account to use. Try again, and choose your account there.",
            $"If it keeps happening, sign out of {provider} in this browser first."),
        "consent_required" => new(
            $"{provider} needs consent before you can sign in to HomePort. Try again and allow it there, or ask an Admin.",
            $"Approve HomePort for everyone in {provider}."),
        "unmet_authentication_requirements" => new(
            $"{provider} couldn't confirm the second sign-in step HomePort asked for. Set one up in {provider}, then try again.",
            "Check the acr value in HomePort's single sign-on settings."),
        "invalid_client" or "unauthorized_client" => new(
            $"{provider} doesn't accept HomePort as an app, so signing in with it doesn't work right now. Ask an Admin to fix it.",
            $"Check that the client ID in HomePort's single sign-on settings is the one {provider} has, and that the app is switched on there.",
            StopsEverybody: true),
        "invalid_grant" => new(
            $"{provider} didn't accept this sign-in any more. It took too long or was used already. Please start again.",
            $"If it keeps happening, check HomePort's redirect address in {provider}, and the clock on both servers."),
        "invalid_scope" => new(
            $"{provider} doesn't give HomePort all it asks for, so signing in with it doesn't work right now. Ask an Admin to fix it.",
            $"Check that {provider} allows the scopes in HomePort's single sign-on settings.",
            StopsEverybody: true),
        "invalid_request" or "unsupported_response_type" or "unsupported_grant_type" or "request_not_supported" or "request_uri_not_supported" or
            "invalid_request_uri" or "invalid_request_object" or "registration_not_supported" => new(
            $"{provider} didn't accept the way HomePort asks people to sign in, so it doesn't work right now. Ask an Admin to fix it.",
            $"Check HomePort's redirect address in {provider}, and that the app may use the authorization code flow. HomePort's log has the error.",
            StopsEverybody: true),
        _ => new(
            $"Signing in with {provider} ended with an error HomePort doesn't know. Try again, and if it happens again, ask an Admin.",
            "HomePort's log has the error.",
            StopsEverybody: true),
    };

    /// <summary>What a provider sent, for the log: an address can hold anything, so it's one short line without characters that change how it reads.</summary>
    public static string ForLog(string? error, string? description)
    {
        var text = string.Join(": ", new[] { error, description }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return DockRules.Text(text[..Math.Min(text.Length, 300)], 300) ?? string.Empty;
    }

    /// <summary>
    /// Organizr's answer to a failed callback: an HTML page with status 200, the message and a link back. It looks like
    /// the sign-in page (Components/Layout/SignInLayout.razor): same theme cookie, background and card.
    /// </summary>
    /// <remarks>"Try again" goes to the sign-in page, or to <paramref name="retry"/> (a path on HomePort) when that's the step to repeat.</remarks>
    public static IResult Page(HttpContext http, string message, string? retry = null, string retryText = "Try again") =>
        new ChromePage("Sign-in failed", "Sign-in didn't work", message, retry ?? AuthSetup.SignInPath, retryText, null);

    /// <summary>The same page with everything <paramref name="problem"/> knows: what an Admin can do, and where to set up what's missing.</summary>
    public static IResult Page(OidcSignInException problem, string? retry = null) =>
        new ChromePage("Sign-in failed", "Sign-in didn't work", problem.Message, retry ?? problem.SignInAgain ?? AuthSetup.SignInPath, problem.SetUp is null || retry is not null ? "Try again" : "Sign in again", null)
        {
            ForAdmins = problem.ForAdmins,
            SetUp = problem.SetUp,
            // Linking an account: they're signed in already.
            StopsEverybody = problem.StopsEverybody && retry is null,
        };

    /// <summary>
    /// A page in the sign-in page's look that goes on to <paramref name="url"/> by itself (a meta refresh, so it works
    /// after a form post, which Content-Security-Policy form-action keeps from redirecting off HomePort), with a link too.
    /// </summary>
    public static IResult ContinuePage(string title, string heading, string text, string url, string linkText) =>
        new ChromePage(title, heading, text, url, linkText, url);

    /// <summary>
    /// Where confirming in a new tab ends: js/confirm-done.js tells the form that opened it (<paramref name="page"/>)
    /// <paramref name="result"/>. "Try again" goes to <paramref name="retry"/>, a path on HomePort.
    /// </summary>
    public static IResult ConfirmedPage(string title, string heading, string message, string? retry, bool failed, string result, string? page) =>
        new ChromePage(title, heading, message, retry, "Try again", null) { Failed = failed, ConfirmResult = result, ConfirmPage = page };

    private sealed class ChromePage(string title, string heading, string message, string? link, string? linkText, string? refreshTo) : IResult
    {
        public bool Failed { get; init; } = refreshTo is null;

        public string? ConfirmResult { get; init; }

        public string? ConfirmPage { get; init; }

        public string? ForAdmins { get; init; }

        public OidcPageLink? SetUp { get; init; }

        public bool StopsEverybody { get; init; }

        public async Task ExecuteAsync(HttpContext http)
        {
            var encoder = HtmlEncoder.Default;
            var root = http.Request.PathBase;
            var themeChoice = ThemeCookie.Chosen(http.Request);
            // A local link is relative to HomePort's path base; the page that continues elsewhere links there as it is.
            var linkHref = link?.StartsWith('/') == true ? root + link : link;
            // Setting something up comes first, in a tab of its own, so this page is still here to sign in again afterwards.
            var setUp = SetUp is null ? string.Empty
                : $"<a class=\"hp-button hp-signin-continue\" href=\"{encoder.Encode(SetUp.Url)}\" target=\"_blank\" rel=\"noopener\">{encoder.Encode(SetUp.Text)}</a>\n";
            var button = linkHref is null ? string.Empty : $"{setUp}<a class=\"{(SetUp is null ? "hp-button" : "hp-signin-secondary")} hp-signin-continue\" href=\"{encoder.Encode(linkHref)}\">{encoder.Encode(linkText!)}</a>";
            var forAdmins = ForAdmins is null ? string.Empty : $"\n<p class=\"hp-signin-hint\">For Admins: {encoder.Encode(ForAdmins)}</p>";
            var local = StopsEverybody && await ShipMode.IsOnAsync(http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestAborted)
                ? $"<a href=\"{encoder.Encode(root + LocalAccount.SignInPath)}\">Local account</a>"
                : string.Empty;
            var confirmed = ConfirmResult is null ? string.Empty
                : $"\n<script src=\"{encoder.Encode(root + "/js/confirm-done.js")}\" data-result=\"{encoder.Encode(ConfirmResult)}\" data-page=\"{encoder.Encode(ConfirmPage ?? string.Empty)}\"></script>";
            var refresh = refreshTo is null ? string.Empty : $"\n<meta http-equiv=\"refresh\" content=\"0;url={encoder.Encode(linkHref!)}\" />";
            var theme = themeChoice is null ? string.Empty : $" data-theme=\"{themeChoice}\"";
            var background = http.RequestServices.GetRequiredService<SigninBackground>();
            var settings = await background.GetSettingsAsync(http.RequestAborted);
            var photo = background.UrlFor(settings) is { } url
                ? (Class: " ow-signin-photo",
                   Style: string.Create(CultureInfo.InvariantCulture, $" style=\"--ow-signin-dim: {settings.EffectiveDim / 100.0:0.00};\""),
                   Backdrop: $"<div class=\"ow-signin-backdrop\" style=\"background-image: url('{encoder.Encode(root + url)}')\" aria-hidden=\"true\"></div>")
                : (Class: string.Empty, Style: string.Empty, Backdrop: string.Empty);
            var html = $"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <meta name="color-scheme" content="light dark" />
                <title>{encoder.Encode(title)} · HomePort</title>{refresh}
                <link rel="icon" type="image/svg+xml" href="{encoder.Encode(root + "/homeport-logo.svg")}" />
                {HomePortSignIn.Stylesheets(root)}
                </head>
                <body>
                <div class="ow-signin-page{photo.Class}"{theme}{photo.Style} data-ow-theme-cookie="{ThemeCookie.Name}">
                {photo.Backdrop}
                <main class="ow-signin-main">
                {HomePortSignIn.Brand(root + "/homeport-logo.svg")}
                <section class="ow-signin-card hp-signin">
                <h1>{encoder.Encode(heading)}</h1>
                <p class="{(Failed ? "hp-signin-error" : "hp-signin-intro")}" role="{(Failed ? "alert" : "status")}">{encoder.Encode(message)}</p>{forAdmins}
                {button}
                <p class="hp-signin-links">{local}<a href="{encoder.Encode(root + "/")}">Back to HomePort</a></p>
                </section>
                {SignInChrome.ThemeSwitcher(themeChoice)}
                </main>
                </div>
                <script src="{encoder.Encode(root + "/_content/OwnWaters.UI/ownwaters-signin.js")}"></script>
                <script src="{encoder.Encode(root + "/signin.js")}"></script>{confirmed}
                </body>
                </html>
                """;
            http.Response.Headers.CacheControl = "no-store";
            await Results.Content(html, "text/html; charset=utf-8", statusCode: StatusCodes.Status200OK).ExecuteAsync(http);
        }
    }
    private static string MidSentence(string text) => text.Replace(" " + Unnamed, " the identity provider", StringComparison.Ordinal);

    private const string ClientSecretExpired =
        "The client secret has expired. Create a new one in the app registration and enter it in HomePort's single sign-on settings.";

    private static bool HasCode(string? description, long code) =>
        description is not null && AadstsCode().Matches(description).Any(m => m.Groups[1].Value == code.ToString(CultureInfo.InvariantCulture));

    [GeneratedRegex(@"AADSTS(\d+)")]
    private static partial Regex AadstsCode();
}
