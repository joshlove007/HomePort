using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.SelfService;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// <c>POST /api/v2/users/register</c> (docs/spec/api/users-groups.md) on HomePort's own self-registration
/// (<see cref="Registration"/>): its switch, group, registration password, email confirmation, name rules and
/// per-address limit all apply. An account created at once is signed in for <c>rememberMeDays</c>, as in Organizr; with
/// email confirmation on, nothing exists until the emailed link is used and the answer only says to check the email.
/// </summary>
internal static class RegisterCompatEndpoints
{
    public static RouteGroupBuilder MapRegisterCompat(this RouteGroupBuilder api)
    {
        // Anonymous, so the origin check is what keeps another site from registering through visitors' browsers.
        api.MapPost("/users/register", RegisterAsync).RequireCompatFormKey();
        return api;
    }

    private static async Task<IResult> RegisterAsync(HttpContext http, HomePortDb db, PasswordSignIn signIn, CancellationToken cancellationToken)
    {
        var state = await Registration.StateAsync(http.RequestServices, cancellationToken);
        if (!state.Open)
        {
            return NotEnabled();
        }

        var body = await CompatRequest.ReadAsync(http, cancellationToken);
        (string Key, string Label)[] required = [("email", "Email"), ("username", "Username"), ("password", "Password"), ("registrationPassword", "Registration Password")];
        foreach (var (key, label) in required.Where(field => state.NeedsPassword || field.Key != "registrationPassword"))
        {
            if (string.IsNullOrEmpty(body.GetValueOrDefault(key)))
            {
                return OrganizrResponse.Error($"{label} was not supplied", StatusCodes.Status422UnprocessableEntity);
            }
        }

        var username = body["username"]!.Trim();
        var email = body["email"]!.Trim();
        var password = body["password"]!;
        var result = await Registration.RegisterAsync(http, new RegistrationForm(username, email, password, password, body.GetValueOrDefault("registrationPassword")));
        switch (result)
        {
            case RegistrationResult.Created:
                break;
            case RegistrationResult.CheckEmail:
                return OrganizrResponse.Success(message: "Check your email to finish creating your account");
            default:
                return Refusal(http, result, username, email);
        }

        // Signed in like a password sign-in: the session, audit, and signed-in hooks (the compat cookie, SSO cookies).
        var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username && u.AuthSource == Registration.AuthSource, cancellationToken);
        if (user is null)
        {
            return OrganizrResponse.Success(message: "User created");
        }

        var settings = await signIn.GetSettingsAsync(cancellationToken);
        var check = new PasswordCheck(SignInStatus.Success, user, PasswordSignIn.LocalMethod) { Stamp = user.SecurityStamp };
        await signIn.CompleteAsync(http, settings, check, password, remember: true, cancellationToken);
        return OrganizrResponse.Success(message: "User created");
    }

    private static IResult NotEnabled() =>
        OrganizrResponse.Error("Registration is not enabled", StatusCodes.Status422UnprocessableEntity);

    private static IResult Refusal(HttpContext http, RegistrationResult result, string username, string email) => result switch
    {
        RegistrationResult.CrossSite => CompatFormKey.NotAuthorized(http.Request),
        RegistrationResult.NotOffered => NotEnabled(),
        RegistrationResult.Limited => OrganizrResponse.Error("Too many requests. Try again later.", StatusCodes.Status429TooManyRequests),
        RegistrationResult.WrongPassword => OrganizrResponse.Error("Registration Password was incorrect", StatusCodes.Status401Unauthorized),
        RegistrationResult.BadUsername => OrganizrResponse.Error(
            "Username must be 2 to 50 letters, digits, dots, dashes or underscores, starting with a letter or digit", StatusCodes.Status409Conflict),
        RegistrationResult.UsernameTaken => OrganizrResponse.Error($"Username: {username} is already taken", StatusCodes.Status409Conflict),
        RegistrationResult.BadEmail => OrganizrResponse.Error("Email is not a valid email", StatusCodes.Status409Conflict, new Dictionary<string, string> { ["email"] = email }),
        RegistrationResult.EmailTaken => OrganizrResponse.Error($"Email: {email} is already taken", StatusCodes.Status409Conflict),
        RegistrationResult.TooShort => OrganizrResponse.Error($"Password must be at least {PasswordDialog.MinimumLength} characters", StatusCodes.Status409Conflict),
        RegistrationResult.TooLong => OrganizrResponse.Error($"String is over limit of: {UserRules.PasswordLimit}", StatusCodes.Status409Conflict),
        _ => OrganizrResponse.Error("Registration failed", StatusCodes.Status409Conflict),
    };
}
