using System.Text.Encodings.Web;
using HomePort.Web.Components.Layout;

namespace HomePort.Web.Homepage.Widgets.Donate;

/// <summary>
/// Where Stripe sends the donor back: <c>GET /api/v2/homepage/donate/success</c>, <c>/cancel</c> and <c>/error</c>, small
/// HTML pages in the sign-in page's look (as Organizr's are HTML, docs/spec/api/index.md). They show fixed text only and
/// read nothing from the query, so a link can't make them say anything else.
/// </summary>
internal static class DonatePages
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/homepage/donate/success", (HttpContext http) => Page(http, "Thank you!", "Your donation went through. Stripe emails a receipt."));
        api.MapGet("/homepage/donate/cancel", (HttpContext http) => Page(http, "Donation cancelled", "Nothing was charged. You can donate any time from the homepage."));
        api.MapGet("/homepage/donate/error", (HttpContext http) => Page(http, "The donation didn't work", "Something went wrong with the payment. Try again later."));
    }

    private static IResult Page(HttpContext http, string heading, string message)
    {
        var encoder = HtmlEncoder.Default;
        var root = http.Request.PathBase;
        var theme = SignInChrome.ThemeFrom(http.Request) is { } choice ? $" data-theme=\"{choice}\"" : string.Empty;
        var html = $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <meta name="color-scheme" content="light dark" />
            <title>{encoder.Encode(heading)} · HomePort</title>
            <link rel="icon" type="image/svg+xml" href="{encoder.Encode(root + "/homeport-logo.svg")}" />
            <link rel="stylesheet" href="{encoder.Encode(root + "/app.css")}" />
            <link rel="stylesheet" href="{encoder.Encode(root + "/signin.css")}" />
            </head>
            <body>
            <div class="hp-signin-page"{theme}>
            <main class="hp-signin-main">
            {SignInChrome.Brand(root + "/homeport-logo.svg")}
            <section class="hp-card hp-signin">
            <h1>{encoder.Encode(heading)}</h1>
            <p>{encoder.Encode(message)}</p>
            <a class="hp-button hp-signin-continue" href="{encoder.Encode(root + "/")}">Back to HomePort</a>
            </section>
            </main>
            </div>
            </body>
            </html>
            """;
        http.Response.Headers.CacheControl = "no-store";
        return Results.Content(html, "text/html; charset=utf-8");
    }
}
