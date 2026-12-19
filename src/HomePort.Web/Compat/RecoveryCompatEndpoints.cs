using HomePort.Web.SelfService;

namespace HomePort.Web.Compat;

/// <summary>
/// <c>POST /api/v2/users/recover</c> (docs/spec/api/users-groups.md). Like Organizr it always answers 200 with the
/// same message, whether or not an account has that address. Unlike Organizr it never replaces the password (which
/// would let anyone lock anyone out): the account's owner gets a single-use reset link, as from the sign-in page.
/// </summary>
internal static class RecoveryCompatEndpoints
{
    public const string Sent = "If an account has that address, an email with what to do next is on its way.";

    public static RouteGroupBuilder MapRecoveryCompat(this RouteGroupBuilder api)
    {
        // Anonymous, so the origin check is what keeps another site from sending recovery mail through visitors' browsers.
        api.MapPost("/users/recover", RecoverAsync).RequireCompatFormKey();
        return api;
    }

    private static async Task<IResult> RecoverAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var body = await CompatRequest.ReadAsync(http, cancellationToken);
        return await PasswordRecovery.RequestAsync(http, body.GetValueOrDefault("email")) switch
        {
            RecoveryRequestResult.Missing => OrganizrResponse.Error("Email was not supplied", StatusCodes.Status422UnprocessableEntity),
            RecoveryRequestResult.Unavailable => OrganizrResponse.Error("Email functionality is not enabled", StatusCodes.Status422UnprocessableEntity),
            RecoveryRequestResult.Limited => OrganizrResponse.Error("Too many requests. Try again later.", StatusCodes.Status429TooManyRequests),
            _ => OrganizrResponse.Success(message: Sent),
        };
    }
}
