using HomePort.Data;
using HomePort.Web.Compat;

namespace HomePort.Web.Auth.DirectoryGroups;

/// <summary>The directory group mapping's "Test as user" as an endpoint, for scripts and tests. Admins only.</summary>
internal static class DirectoryGroupEndpoints
{
    public const string PreviewPath = "/api/directory-groups/preview";

    public static IEndpointRouteBuilder MapDirectoryGroupEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(PreviewPath, PreviewAsync).RequireGroup(GroupLevels.Admin);
        return app;
    }

    /// <summary><see cref="Groups"/>: a mapping to try instead of the saved one (nothing is saved).</summary>
    internal sealed record PreviewRequest(string? Username, DirectoryGroupSettings? Groups);

    /// <summary>
    /// <c>{"username": "..."}</c> in, <see cref="DirectoryGroupPreviewResult"/> out (or <c>{"error": "..."}</c> with 400,
    /// 403 or 429). Only from HomePort's own pages or a script: another site can't make an admin's browser run lookups.
    /// </summary>
    private static async Task<IResult> PreviewAsync(HttpContext http, PreviewRequest? body, CancellationToken cancellationToken)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (body?.Groups is { } draft && await DirectoryGroupsAdmin.ProblemAsync(http.RequestServices.GetRequiredService<HomePortDb>(), draft, cancellationToken) is { } problem)
        {
            return Results.Json(new { error = problem }, statusCode: StatusCodes.Status400BadRequest);
        }

        var (result, error) = await DirectoryGroupPreview.RunAsync(http.RequestServices, CurrentUser.From(http), body?.Username, body?.Groups, cancellationToken);
        return error is not null ? Results.Json(new { error = error.Message }, statusCode: error.Status) : Results.Json(result);
    }
}
