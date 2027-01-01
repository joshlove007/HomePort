using HomePort.Data;
using HomePort.Web.Compat;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Where the box on an admin page (<c>ConfirmBox</c>) sends the code or password typed. A request of its own, because the
/// limits on wrong ones go by the visitor's address, which a page's open connection doesn't have.
/// </summary>
internal static class ConfirmEndpoints
{
    public const string AnswerPath = SignInProof.PagePath + "/answer";

    /// <param name="NoRecoveryCode">What's asked for takes no recovery code, so one isn't used up for nothing.</param>
    internal sealed record Answer(string? Code, string? Password, bool NoRecoveryCode)
    {
        // The generated ToString would print them.
        public override string ToString() => "Answer { *** }";
    }

    public static void MapConfirmEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost(AnswerPath, AnswerAsync).RequireGroup(GroupLevels.AnySignedIn);

    /// <summary><c>{"ok": true}</c>, or <c>{"ok": false, "message": "..."}</c>. Only from HomePort's own pages.</summary>
    private static async Task<IResult> AnswerAsync(HttpContext http, Answer? body)
    {
        if (!CompatFormKey.IsSameOrigin(http.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        http.Response.Headers.CacheControl = "no-store";
        var problem = await SignInProof.AnswerAsync(http, CurrentUser.From(http), body?.Code, body?.Password, recoveryCode: body?.NoRecoveryCode != true);
        return Results.Json(new { ok = problem is null, message = problem is { } wrong ? SignInProof.Words(wrong) : null });
    }
}
