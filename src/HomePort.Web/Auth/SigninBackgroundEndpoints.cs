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
            if (current.File != file)
            {
                return Results.NotFound();
            }

            // Opened here, not when the response is written: a replace or remove may delete the file at any moment, and
            // an open stream keeps reading the photo it opened (FileShare.Delete lets the delete go ahead meanwhile).
            FileStream stream;
            try
            {
                stream = new FileStream(Path.Combine(background.Folder, file), FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return Results.NotFound();
            }

            http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Stream(stream, Tabs.TabIcons.ContentType(file),
                entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{Path.GetFileNameWithoutExtension(file)}\""));
        });
    }
}
