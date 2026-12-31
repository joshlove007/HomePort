using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using HomePort.Web.Components.Layout;
using OwnWaters.UI.SignIn;

namespace HomePort.Web.Auth.Oidc;

/// <summary>A sign-in that can't go on. <see cref="Exception.Message"/> is shown to the person signing in, so it never holds secrets.</summary>
internal class OidcSignInException(string message) : Exception(message);

/// <summary>The identity provider (or Microsoft Graph) couldn't be reached or didn't answer usefully: worth trying again later.</summary>
internal sealed class OidcProviderUnreachableException(string message) : OidcSignInException(message);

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

    /// <summary>The message for an <c>error</c> the identity provider sent to the callback.</summary>
    public static string ForAuthorizeError(string error, string? description) => error switch
    {
        _ when HasCode(description, 65001) || error == "consent_required" =>
            "The app registration needs consent before you can sign in. An admin has to grant consent for its permissions in Microsoft Entra ID.",
        _ when HasCode(description, 50105) =>
            "Your account isn't assigned to HomePort's app registration. Ask an admin to assign you to it.",
        _ when HasCode(description, 7000222) =>
            ClientSecretExpired,
        "access_denied" when string.IsNullOrWhiteSpace(description) => "Sign-in was cancelled or denied.",
        _ => string.IsNullOrWhiteSpace(description) ? "Unknown error" : description,
    };

    /// <summary>The message for an error answer from the token endpoint.</summary>
    public static string ForTokenError(string? error, string? description, IReadOnlyCollection<long> codes, bool usesCertificate)
    {
        if (codes.Contains(7000222) || HasCode(description, 7000222))
        {
            return ClientSecretExpired;
        }

        if (codes.Contains(700027) || HasCode(description, 700027))
        {
            return "The identity provider didn't accept HomePort's certificate. Upload the certificate from HomePort's single sign-on settings to the app registration.";
        }

        if (codes.Contains(7000215) || HasCode(description, 7000215) || error == "invalid_client")
        {
            return usesCertificate
                ? "The identity provider rejected HomePort's client id or certificate. Check the client id and that the certificate is uploaded to the app registration."
                : "The identity provider rejected HomePort's client id or secret. Check them in the single sign-on settings.";
        }

        return string.IsNullOrWhiteSpace(description)
            ? $"Failed to exchange authorization code. {error}".TrimEnd()
            : $"Failed to exchange authorization code. {description}";
    }

    /// <summary>
    /// Organizr's answer to a failed callback: an HTML page with status 200, the message and a link back. It looks like
    /// the sign-in page (Components/Layout/SignInLayout.razor): same theme cookie, background and card.
    /// </summary>
    /// <remarks>"Try again" goes to the sign-in page, or to <paramref name="retry"/> (a path on HomePort) when that's the step to repeat.</remarks>
    public static IResult Page(HttpContext http, string message, string? retry = null, string retryText = "Try again") =>
        new ChromePage("Sign-in failed", "Sign-in didn't work", message, retry ?? AuthSetup.SignInPath, retryText, null);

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

        public async Task ExecuteAsync(HttpContext http)
        {
            var encoder = HtmlEncoder.Default;
            var root = http.Request.PathBase;
            var themeChoice = ThemeCookie.Chosen(http.Request);
            // A local link is relative to HomePort's path base; the page that continues elsewhere links there as it is.
            var linkHref = link?.StartsWith('/') == true ? root + link : link;
            var button = linkHref is null ? string.Empty : $"<a class=\"hp-button hp-signin-continue\" href=\"{encoder.Encode(linkHref)}\">{encoder.Encode(linkText!)}</a>";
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
                <p class="{(Failed ? "hp-signin-error" : "hp-signin-intro")}" role="{(Failed ? "alert" : "status")}">{encoder.Encode(message)}</p>
                {button}
                <p class="hp-signin-links"><a href="{encoder.Encode(root + "/")}">Back to HomePort</a></p>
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
    private const string ClientSecretExpired =
        "The client secret has expired. Create a new one in the app registration and enter it in HomePort's single sign-on settings.";

    private static bool HasCode(string? description, long code) =>
        description is not null && AadstsCode().Matches(description).Any(m => m.Groups[1].Value == code.ToString(CultureInfo.InvariantCulture));

    [GeneratedRegex(@"AADSTS(\d+)")]
    private static partial Regex AadstsCode();
}
