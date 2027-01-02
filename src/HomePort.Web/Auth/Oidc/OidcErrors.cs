using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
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
    protected OidcSignInException(OidcProblem problem) : this(problem.Message) => (ForAdmins, Kind) = (problem.ForAdmins, problem.Kind);

    /// <summary><paramref name="problem"/> to throw: what it's called decides what it does, so the two can't disagree.</summary>
    public static OidcSignInException For(OidcProblem problem, string? providerSaid = null, string? detail = null, string? signInAgain = null) =>
        problem.Kind == OidcErrorKind.Trouble
            ? new OidcProviderUnreachableException(problem) { ProviderSaid = providerSaid, Detail = detail, SignInAgain = signInAgain }
            : new OidcSignInException(problem) { ProviderSaid = providerSaid, Detail = detail, SignInAgain = signInAgain };

    public OidcErrorKind Kind { get; init; }

    /// <summary>What an Admin can do about it, under the message.</summary>
    public string? ForAdmins { get; init; }

    /// <summary>The provider's own words (<see cref="OidcErrors.ForLog"/>), for the log only.</summary>
    public string? ProviderSaid { get; init; }

    /// <summary>What went wrong underneath, when the provider said nothing, for the log only.</summary>
    public string? Detail { get; init; }

    /// <summary>Where to set up what's missing: an address HomePort has saved, never one from the request.</summary>
    public OidcPageLink? SetUp { get; init; }

    /// <summary>The path on HomePort that starts this sign-in again, when that's more use than the sign-in page.</summary>
    public string? SignInAgain { get; init; }

    /// <summary>The provider itself answered <c>invalid_client</c> where HomePort redeems codes: it refuses the client or its secret, whoever is signing in.</summary>
    public bool ClientRefused { get; set; }

    /// <summary>Nobody gets in with the provider right now. While HomePort follows SHIP, the page offers the Local account then.</summary>
    public bool StopsEverybody => Kind != OidcErrorKind.Refused;

    public string LogText => !string.IsNullOrEmpty(ProviderSaid) ? $"{Message} (The provider sent: {ProviderSaid})"
        : Detail is null ? Message : $"{Message} ({Detail})";
}

/// <summary>A message for the person signing in, and what an Admin can do about it.</summary>
internal sealed record OidcProblem(string Message, string? ForAdmins = null, OidcErrorKind Kind = OidcErrorKind.Refused);

/// <summary>What kind of error stops a sign-in, and so what becomes of a session that's only being checked again.</summary>
internal enum OidcErrorKind
{
    /// <summary>The provider's verdict on this person or this try.</summary>
    Refused,

    /// <summary>Nobody gets in with the provider until somebody fixes how it and HomePort are set up. An error HomePort doesn't know counts as that.</summary>
    SetUp,

    /// <summary>The provider is having trouble, or gave no verdict: worth trying again later, and a session stays as it is.</summary>
    Trouble,
}

/// <summary>The provider an error came from.</summary>
/// <param name="Name">What it's called, for the start of a sentence too.</param>
/// <param name="Ship">It's SHIP, which says "temporarily unavailable" when its directory doesn't answer.</param>
/// <param name="Entra">It's Microsoft Entra, so Microsoft's own codes count.</param>
internal sealed record OidcSender(string Name, bool Ship = false, bool Entra = false)
{
    /// <summary>A provider HomePort can't name.</summary>
    public static OidcSender Unknown { get; } = new("The identity provider");
}

/// <summary>Where a provider's error reached HomePort.</summary>
internal enum OidcErrorPlace
{
    /// <summary>In an address no sign-in of this browser waits for: anybody can make one up.</summary>
    Link,

    /// <summary>In the address, as the answer to what this browser started.</summary>
    Callback,

    /// <summary>From the token address.</summary>
    Token,
}

/// <summary>A link on the page a failed sign-in ends on.</summary>
internal sealed record OidcPageLink(string Url, string Text);

/// <summary>The identity provider (or Microsoft Graph) couldn't be reached or didn't answer usefully: worth trying again later.</summary>
internal sealed class OidcProviderUnreachableException : OidcSignInException
{
    public OidcProviderUnreachableException(string message) : base(message) => Kind = OidcErrorKind.Trouble;

    /// <summary>Through <see cref="OidcSignInException.For"/> only.</summary>
    internal OidcProviderUnreachableException(OidcProblem problem) : base(problem)
    {
    }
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

    /// <summary>
    /// What an error answer from a provider means, wherever it came in: what people read, what Admins can do, what the log
    /// gets, and whether it stops everybody. An <see cref="OidcProviderUnreachableException"/> when it's worth trying later.
    /// </summary>
    /// <param name="description">Never gets on the page: only the codes in it that HomePort knows count, and only Microsoft Entra's.</param>
    /// <param name="trouble">The answer itself (its status, or no JSON) already says the provider is having trouble.</param>
    public static OidcSignInException Answered(
        OidcErrorPlace place, OidcSender from, string? error, string? description,
        IReadOnlyCollection<long>? codes = null, bool usesCertificate = false, bool trouble = false)
    {
        // No error code at all is a maintenance or proxy page, not the provider's verdict.
        var problem = trouble || string.IsNullOrWhiteSpace(error)
            ? Explain(error == "temporarily_unavailable" ? error : "server_error", from.Name, from.Ship)
            : (from.Entra && place != OidcErrorPlace.Link ? ForMicrosoft(from.Name, Has) : null)
              ?? (place == OidcErrorPlace.Token && (error == "invalid_client" || (from.Entra && Has(7000215))) ? Rejected() : Explain(error, from.Name, from.Ship));
        if (from == OidcSender.Unknown)
        {
            problem = problem with { Message = MidSentence(problem.Message), ForAdmins = problem.ForAdmins is null ? null : MidSentence(problem.ForAdmins) };
        }

        return OidcSignInException.For(problem, ForLog(error, description));

        bool Has(long code) => codes?.Contains(code) == true || HasCode(description, code);

        OidcProblem Rejected() => new(
            usesCertificate
                ? $"{from.Name} rejected HomePort's client ID or certificate. Check the client ID and that the certificate is uploaded to the app registration."
                : $"{from.Name} rejected HomePort's client ID or secret. Check them in the single sign-on settings.",
            Kind: OidcErrorKind.SetUp);
    }

    /// <summary>
    /// The provider's answer didn't even come: it can't be reached, or what HomePort knows about it (its settings, its
    /// discovery document) can't work, which trying again doesn't change.
    /// </summary>
    /// <param name="signInAgain">See <see cref="OidcSignInException.SignInAgain"/>.</param>
    public static OidcSignInException NoAnswer(Exception cause, OidcSender from, string? signInAgain = null) =>
        OidcSignInException.For(
            cause is HttpRequestException or JsonException or OperationCanceledException
                ? new($"{from.Name} can't be reached right now. Try again in a moment.", $"Check that {from.Name} is running and that HomePort's server can reach it.", OidcErrorKind.Trouble)
                : new(
                    $"{from.Name} isn't set up right for HomePort, so signing in with it doesn't work right now. Ask an Admin to fix it.",
                    cause is OidcConfigurationException ? cause.Message : "HomePort's log has the error.",
                    OidcErrorKind.SetUp),
            detail: cause.Message, signInAgain: signInAgain);

    /// <summary>HomePort can't read the secret Connect SHIP stored, so it asks <paramref name="provider"/> nothing.</summary>
    public static OidcSignInException UnreadableSecret(string provider) => OidcSignInException.For(new(
        $"HomePort can't read its stored secret for {provider}, so signing in with it doesn't work right now. Ask an Admin to fix it.",
        ConnectAgain,
        OidcErrorKind.SetUp));

    /// <summary>What mends a secret from Connect SHIP that can't be read.</summary>
    public const string ConnectAgain = "This can happen after a restore. Connect SHIP again from its page under Admin > Single sign-on, and HomePort gets a new secret.";

    // Microsoft Entra's own codes (AADSTS...), where they say more than the standard one next to them.
    private static OidcProblem? ForMicrosoft(string provider, Func<long, bool> has) =>
        has(65001) ? new("The app registration needs consent before you can sign in. An admin has to grant consent for its permissions in Microsoft Entra ID.")
        : has(50105) ? new("Your account isn't assigned to HomePort's app registration. Ask an admin to assign you to it.")
        : has(7000222) ? new("The client secret has expired. Create a new one in the app registration and enter it in HomePort's single sign-on settings.", Kind: OidcErrorKind.SetUp)
        : has(700027) ? new($"{provider} didn't accept HomePort's certificate. Upload the certificate from HomePort's single sign-on settings to the app registration.", Kind: OidcErrorKind.SetUp)
        : null;

    /// <summary>The standard error codes of OAuth 2.0 (RFC 6749) and OpenID Connect (Core 3.1.2.6), in words that say what to do.</summary>
    private static OidcProblem Explain(string error, string provider, bool ship) => error switch
    {
        "temporarily_unavailable" when ship => new(
            $"{provider} can't reach the directory right now. Try again in a moment.",
            $"Check that the directory is running and that {provider} can reach it.",
            OidcErrorKind.Trouble),
        "temporarily_unavailable" => new(
            $"{provider} is too busy or down for maintenance right now. Try again in a moment.",
            $"If it goes on, check {provider} itself.",
            OidcErrorKind.Trouble),
        "server_error" => new(
            $"{provider} had a problem on its side, so you aren't signed in. Try again in a moment.",
            $"If it goes on, look in {provider}'s own log.",
            OidcErrorKind.Trouble),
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
            OidcErrorKind.SetUp),
        "invalid_grant" => new(
            $"{provider} didn't accept this sign-in any more. It took too long or was used already. Please start again.",
            $"If it keeps happening, check HomePort's redirect address in {provider}, and the clock on both servers."),
        "invalid_scope" => new(
            $"{provider} doesn't give HomePort all it asks for, so signing in with it doesn't work right now. Ask an Admin to fix it.",
            $"Check that {provider} allows the scopes in HomePort's single sign-on settings.",
            OidcErrorKind.SetUp),
        "invalid_request" or "unsupported_response_type" or "unsupported_grant_type" or "request_not_supported" or "request_uri_not_supported" or
            "invalid_request_uri" or "invalid_request_object" or "registration_not_supported" => new(
            $"{provider} didn't accept the way HomePort asks people to sign in, so it doesn't work right now. Ask an Admin to fix it.",
            $"Check HomePort's redirect address in {provider}, and that the app may use the authorization code flow. HomePort's log has the error.",
            OidcErrorKind.SetUp),
        _ => new(
            $"Signing in with {provider} ended with an error HomePort doesn't know. Try again, and if it happens again, ask an Admin.",
            "HomePort's log has the error.",
            OidcErrorKind.SetUp),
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

    private static string MidSentence(string text) => text.Replace(" " + OidcSender.Unknown.Name, " the identity provider", StringComparison.Ordinal);

    private static bool HasCode(string? description, long code) =>
        description is not null && AadstsCode().Matches(description).Any(m => m.Groups[1].Value == code.ToString(CultureInfo.InvariantCulture));

    [GeneratedRegex(@"AADSTS(\d+)")]
    private static partial Regex AadstsCode();
}
