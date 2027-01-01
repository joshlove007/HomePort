using System.Globalization;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// Sign-in and session routes from docs/spec/api/auth.md: <c>POST /login</c>, <c>GET /logout</c> and the
/// <c>/token</c> routes. Forward-auth and OIDC live elsewhere.
/// </summary>
internal static class AuthCompatEndpoints
{
    public const string LockoutCookie = "lockout";

    // Cookies Organizr's logout clears besides its own session cookie (docs/spec/api/auth.md, GET /api/v2/logout).
    // komga_token, like the tautulli and user- cookies, only when the browser sent it (as observed in Organizr).
    private static readonly string[] LogoutCookies = ["mpt", "Auth", "oAuth", "connect.sid", "petio_jwt", "jellyfin_credentials"];

    public static RouteGroupBuilder MapAuthCompat(this RouteGroupBuilder api)
    {
        // Another site's page must not be able to sign its visitor in to an account of its choosing (login CSRF), nor
        // sign them out with a link or an image.
        api.MapPost("/login", LoginAsync).RequireCompatFormKey();
        api.MapGet("/logout", LogoutAsync).RequireCompatFormKey();
        api.MapGet("/token/me", async (HttpContext http, CancellationToken cancellationToken) =>
            OrganizrResponse.Success(await CompatUserObject.ForCallerAsync(http, cancellationToken)));
        api.MapPost("/token/validate", ValidateAsync).WithCompatQuery("Token");
        api.MapDelete("/token/{id}", RevokeAsync).RequireCompatGroup(GroupLevels.AnySignedIn);
        return api;
    }

    private static async Task<IResult> LoginAsync(HttpContext http, PasswordSignIn signIn, CancellationToken cancellationToken)
    {
        var body = await CompatRequest.ReadAsync(http, cancellationToken);
        var settings = await signIn.GetSettingsAsync(cancellationToken);
        var attempts = int.TryParse(body.GetValueOrDefault("loginAttempts"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? count : 0;

        if (attempts > settings.MaxAttempts || http.Request.Cookies.ContainsKey(LockoutCookie))
        {
            return LockedOut(http, settings);
        }

        if (body.ContainsKey("oAuth"))
        {
            return OrganizrResponse.Error("Plex oAuth is not setup", StatusCodes.Status422UnprocessableEntity);
        }

        var password = body.GetValueOrDefault("password") ?? string.Empty;
        var check = await signIn.CheckPasswordAsync(http, settings, body.GetValueOrDefault("username"), password, cancellationToken);
        if (check.Status == SignInStatus.LockedOut || (check.Status == SignInStatus.Failed && attempts >= settings.MaxAttempts))
        {
            return LockedOut(http, settings);
        }

        if (check.Status != SignInStatus.Success || check.User is not { } user)
        {
            return OrganizrResponse.Error(
                await signIn.SettingsUnreadableAsync(cancellationToken) ? PasswordSignIn.SettingsUnreadable : "User credentials incorrect", StatusCodes.Status401Unauthorized);
        }

        // The stamp the password was checked under; a two-factor sign-in only completes while it still holds.
        string? stamp = null;
        if (await signIn.HasTwoFactorAsync(user, cancellationToken))
        {
            stamp = user.SecurityStamp;
            var code = body.GetValueOrDefault("tfaCode");
            if (string.IsNullOrWhiteSpace(code))
            {
                return OrganizrResponse.Warning("2FA Code Needed", statusCode: StatusCodes.Status422UnprocessableEntity);
            }

            switch (await signIn.CheckTwoFactorAsync(http, settings, user, code, stamp, cancellationToken))
            {
                case SignInStatus.Success:
                    break;
                case SignInStatus.LockedOut:
                    return LockedOut(http, settings);
                case SignInStatus.CodeUsed:
                    return OrganizrResponse.Error(FreshCode.UsedMessage, StatusCodes.Status422UnprocessableEntity);
                default:
                    return OrganizrResponse.Error("Wrong 2FA", StatusCodes.Status422UnprocessableEntity);
            }
        }

        return await signIn.CompleteAsync(http, settings, check, password, remember: body.ContainsKey("remember"), cancellationToken, stamp, stamp is null ? null : body.GetValueOrDefault("tfaCode"))
            ? OrganizrResponse.Success()
            : OrganizrResponse.Error("User credentials incorrect", StatusCodes.Status401Unauthorized);
    }

    private static IResult LockedOut(HttpContext http, SigninSettings settings)
    {
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        CompatCookies.Append(http, LockoutCookie, settings.LockoutMs.ToString(CultureInfo.InvariantCulture), now + settings.LockoutLength);
        return OrganizrResponse.Error("User is locked out", StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, CancellationToken cancellationToken)
    {
        // Runs the signing-out hooks too, which clear the compat cookie and any SSO cookies features set.
        await Sessions.EndAsync(http);

        var names = LogoutCookies.Concat(http.Request.Cookies.Keys.Where(name =>
            name.Contains("tautulli", StringComparison.Ordinal) || name.Contains("user-", StringComparison.Ordinal) || name == PortalMenu.KomgaCookie));
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            CompatCookies.Delete(http, name);
        }

        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        CompatCookies.Append(http, "organizr_user_uuid", Guid.NewGuid().ToString(), now.AddDays(7));
        return OrganizrResponse.Success();
    }

    private static async Task<IResult> ValidateAsync(HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        // Query string or form field only; Organizr doesn't read a JSON body here.
        var token = http.Request.Query["Token"].ToString();
        if (token.Length == 0 && http.Request.HasFormContentType)
        {
            token = (await http.Request.ReadFormAsync(cancellationToken))["Token"].ToString();
        }

        var check = await CompatSession.CheckAsync(http, token, cancellationToken);
        switch (check.State)
        {
            case CompatSession.TokenState.Invalid:
                return OrganizrResponse.Error("Token was invalid", StatusCodes.Status403Forbidden, false);
            case CompatSession.TokenState.NotApproved:
            case CompatSession.TokenState.Locked:
                return OrganizrResponse.Error("Token was not in approved list", StatusCodes.Status403Forbidden);
            case CompatSession.TokenState.WrongBrowser:
                // Organizr's quirk: a token used from another browser or address is "successful", with data false.
                return OrganizrResponse.Success(false);
        }

        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == check.Session!.UserId, cancellationToken);
        return OrganizrResponse.Success(await CompatUserObject.ForUserAsync(http, user, check.SessionId, token, check.Claims, cancellationToken), "Token is valid");
    }

    private static async Task<IResult> RevokeAsync(string id, HttpContext http, HomePortDb db, CancellationToken cancellationToken)
    {
        var gone = await AdminWrite.RunAsync(db, async () =>
        {
            if (CurrentUser.From(http).Id is { } userId)
            {
                var sessionIds = await db.Sessions.Where(s => s.UserId == userId && !s.Revoked).Select(s => s.Id).ToListAsync(cancellationToken);
                var match = sessionIds.FirstOrDefault(s => CompatUserObject.PublicSessionId(s).ToString(CultureInfo.InvariantCulture) == id);
                if (match is not null)
                {
                    await db.Sessions.Where(s => s.Id == match).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), cancellationToken);
                    db.AccessChanged();
                }
            }

            return null;
        }, cancellationToken);
        return gone is not null ? gone.ToCompatResult() : OrganizrResponse.Success(message: "Token revoked", statusCode: StatusCodes.Status204NoContent);
    }
}

/// <summary>Reads a compat POST body the way docs/spec/api/index.md, "Request bodies", describes: JSON when the content type says so, else the form.</summary>
internal static class CompatRequest
{
    public static async Task<Dictionary<string, string?>> ReadAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var request = http.Request;
        if (request.ContentType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                using var json = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
                if (json.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in json.RootElement.EnumerateObject())
                    {
                        values[property.Name] = property.Value.ValueKind switch
                        {
                            JsonValueKind.String => property.Value.GetString(),
                            JsonValueKind.Null => null,
                            _ => property.Value.GetRawText(),
                        };
                    }
                }
            }
            catch (JsonException)
            {
            }
        }
        else if (request.HasFormContentType)
        {
            foreach (var (key, value) in await request.ReadFormAsync(cancellationToken))
            {
                values[key] = value.ToString();
            }
        }

        return values;
    }
}
