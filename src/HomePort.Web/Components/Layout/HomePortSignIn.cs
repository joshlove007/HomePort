using System.Text.Encodings.Web;
using OwnWaters.UI.SignIn;

namespace HomePort.Web.Components.Layout;

/// <summary>
/// What HomePort puts in the shared sign-in frame. The sign-in layout (<see cref="SignInLayout"/>) passes it to the
/// library's component; the few pages written as plain HTML (Auth/Oidc/OidcErrors.cs, for one) use the methods here.
/// </summary>
internal static class HomePortSignIn
{
    public const string AppName = "HomePort";

    public const string Tagline = "Every SHIP has a HomePort.";

    private static readonly string[] Styles =
        ["/_content/OwnWaters.UI/ownwaters.css", "/app.css", "/_content/OwnWaters.UI/ownwaters-signin.css", "/signin.css"];

    public static string Brand(string logoUrl) => SignInChrome.Brand(logoUrl, AppName, Tagline);

    /// <summary>The stylesheets of a sign-in page written as plain HTML, in the order the sign-in layout loads them.</summary>
    public static string Stylesheets(PathString root) => string.Concat(
        Styles.Select(path => $"<link rel=\"stylesheet\" href=\"{HtmlEncoder.Default.Encode(root + path)}\" />"));
}
