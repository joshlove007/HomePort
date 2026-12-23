using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using Microsoft.AspNetCore.Mvc;

namespace HomePort.Web.AdminApi;

/// <summary>
/// <c>/api/admin/v1/tokens</c>: list, read and revoke API tokens. There is deliberately no <c>POST</c>: tokens are made
/// by a person on the API tokens page, by <c>admin create-token</c> on the server, or by the setup call, never by a
/// token. A token may revoke itself; revoking another, or clearing ended ones, needs an Admin's session.
/// </summary>
internal static class TokensEndpoints
{
    internal sealed record TokenList(IReadOnlyList<ApiTokensAdmin.TokenView> Items, string? Next);

    public static void MapTokensEndpoints(this RouteGroupBuilder api)
    {
        var tokens = api.MapGroup("/tokens").WithTags("API tokens");

        tokens.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.Read, GroupLevels.Admin)
            .WithName("tokens.list")
            .WithSummary("List API tokens, newest first (never the tokens themselves)")
            .Produces<TokenList>();

        tokens.MapGet("/{id:int}", GetAsync)
            .RequireAdminApi(AgentScopes.Read, GroupLevels.Admin)
            .WithName("tokens.get")
            .WithSummary("Read one API token, with its ETag (its use and status are at /tokens/{id}/use)")
            .Produces<ApiTokensAdmin.TokenResource>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        tokens.MapGet("/{id:int}/use", GetUseAsync)
            .RequireAdminApi(AgentScopes.Read, GroupLevels.Admin)
            .WithName("tokens.use")
            .WithSummary("When and from where an API token was last used, and whether it still works (no ETag)")
            .Produces<ApiTokensAdmin.TokenUse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Any token may revoke itself (scope or not): the one thing a token can do to tokens.
        tokens.MapDelete("/{id:int}", RevokeAsync)
            .RequireAdminApi(AgentScopes.AnyToken, GroupLevels.Admin)
            .WithName("tokens.revoke")
            .WithSummary("Revoke an API token. A token may revoke itself; others need an Admin's session")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        tokens.MapDelete("/", ClearEndedAsync)
            .RequireAdminApi(AgentScopes.Read, GroupLevels.Admin)
            .WithName("tokens.clear-ended")
            .WithSummary("Delete every revoked or expired token (?ended=true). Needs an Admin's session")
            .Produces<ClearResult>()
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }

    internal sealed record ClearResult(int Cleared);

    private static async Task<IResult> ListAsync(AdminCall call, int? limit, string? after, CancellationToken cancellationToken)
    {
        int? afterId = int.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;
        var (items, next) = await ApiTokensAdmin.ListAsync(call.Db, call.Now, limit ?? 100, afterId, cancellationToken);
        return TypedResults.Ok(new TokenList(items, next?.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static async Task<IResult> GetAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        await ApiTokensAdmin.FindAsync(call.Db, id, call.Now, cancellationToken) is { } view
            ? ETags.With(TypedResults.Ok(ApiTokensAdmin.ResourceOf(view)), ApiTokensAdmin.ETagOf(view))
            : NotFound();

    private static async Task<IResult> GetUseAsync(AdminCall call, int id, CancellationToken cancellationToken) =>
        await ApiTokensAdmin.FindAsync(call.Db, id, call.Now, cancellationToken) is { } view
            ? TypedResults.Ok(ApiTokensAdmin.UseOf(view))
            : NotFound();

    private static IResult NotFound() => AdminProblem.Result(StatusCodes.Status404NotFound, "token.not-found", "There's no token with that id.");

    private static async Task<IResult> RevokeAsync(AdminCall call, int id, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        IResult? result = null;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await AsTheyAreNowAsync(call, cancellationToken) is not { } current)
            {
                return SessionEnded;
            }

            var refused = await ApiTokensAdmin.RevokeAsync(current, id, ifMatch, cancellationToken);
            result = refused?.ToProblem() ?? TypedResults.NoContent();
            return refused;
        }, cancellationToken);
        return error?.ToProblem() ?? result!;
    }

    private static readonly AdminError SessionEnded = new(StatusCodes.Status401Unauthorized, "Your session ended. Sign in again.", Code: "auth.required");

    /// <summary>
    /// The call with a session's person re-read inside the write transaction (null once the session ended or they're no
    /// longer a co-admin), so a demotion that came while the request waited for the lock counts. A token was checked
    /// when the request came in, and its own revocation is what it may do.
    /// </summary>
    private static async Task<AdminCall?> AsTheyAreNowAsync(AdminCall call, CancellationToken cancellationToken) =>
        call.IsToken ? call
        : await Components.Admin.AdminPage.ResolveCallerAsync(call.Db, call.Caller, call.Now, cancellationToken) is { } current ? call with { Caller = current }
        : null;

    private static async Task<IResult> ClearEndedAsync(AdminCall call, bool? ended, CancellationToken cancellationToken)
    {
        if (ended != true)
        {
            return AdminProblem.Result(StatusCodes.Status400BadRequest, "tokens.clear-needs-ended", "Say DELETE /api/admin/v1/tokens?ended=true to clear revoked and expired tokens.");
        }

        var cleared = 0;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            if (await AsTheyAreNowAsync(call, cancellationToken) is not { } current)
            {
                return SessionEnded;
            }

            (cleared, var refused) = await ApiTokensAdmin.ClearEndedAsync(current, cancellationToken);
            return refused;
        }, cancellationToken);
        return error?.ToProblem() ?? TypedResults.Ok(new ClearResult(cleared));
    }
}
