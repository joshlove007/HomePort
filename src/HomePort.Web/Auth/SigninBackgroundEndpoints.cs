namespace HomePort.Web.Auth;

internal static class SigninBackgroundEndpoints
{
    /// <summary>
    /// <c>GET /signin/background/&lt;file&gt;</c>: the sign-in page's background photo, to everyone (people see it before
    /// they sign in). The name is the photo's content hash, so it's cached for a year; a new photo gets a new URL.
    /// </summary>
    public static void MapSigninBackgroundEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(SigninBackground.UrlPrefix + "{file}", async (string file, HttpContext http, SigninBackground background) =>
        {
            if (!SigninBackground.IsFileName(file))
            {
                return Results.NotFound();
            }

            // Only the current photo: a replaced or removed one is gone at once, even if its file couldn't be deleted.
            var current = await background.GetSettingsAsync(http.RequestAborted);
            var path = Path.Combine(background.Folder, file);
            if (current.File != file || !File.Exists(path))
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            return Results.File(path, Tabs.TabIcons.ContentType(file), enableRangeProcessing: false);
        });
    }
}
