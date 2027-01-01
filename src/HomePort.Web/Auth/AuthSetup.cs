using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace HomePort.Web.Auth;

/// <summary>The HomePort session cookie and group-level authorization. Sign-in flows build on <see cref="Sessions"/>.</summary>
internal static class AuthSetup
{
    public const string Scheme = "HomePort";

    /// <summary>The session cookie's base name; over https it's <see cref="SessionCookie.SecureName"/> (see <see cref="SessionCookie.Name"/>).</summary>
    public const string CookieName = "homeport_session";
    public const string SignInPath = "/signin";

    /// <summary>Query parameter carrying the return URL, the same name the forward-auth sign-in link uses.</summary>
    public const string ReturnUrlParameter = "rd";

    /// <summary>The sign-in page, coming back to the page open now.</summary>
    public static string SignInUrl(NavigationManager navigation)
    {
        var returnUrl = "/" + navigation.ToBaseRelativePath(navigation.Uri);
        return returnUrl == "/" ? SignInPath : $"{SignInPath}?{ReturnUrlParameter}={Uri.EscapeDataString(returnUrl)}";
    }

    /// <summary>The cookie expires after this long without a visit. The session row's own expiry is the hard limit.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromDays(7);

    public static void AddHomePortAuth(this WebApplicationBuilder builder, HomePortOptions options)
    {
        // First, so its startup check runs before anything that listens or works in the background.
        builder.Services.AddSingleton<ISessionCookieNames, SessionCookieNames>();
        builder.Services.AddOwnWatersIdentity(options.ResolvedDataPath, identity =>
        {
            identity.AppName = "HomePort";
            identity.ProtectionNames = IdentityProtectionNames.HomePort;
            identity.SecretFiles = new() { Roots = [new HomePort.Data.SecretFileRule(options.SecretFileFolder, options.ResolvedDataPath).Folder] };
        });

        builder.Services.AddAuthentication(Scheme)
            .AddCookie(Scheme, cookie =>
            {
                // Always host-only, whatever CookieDomain says; named per request (SessionCookie), __Host- over https.
                cookie.Cookie.Name = CookieName;
                cookie.Cookie.Path = "/";
                cookie.CookieManager = new SessionCookieManager();
                cookie.Cookie.HttpOnly = true;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.Cookie.SameSite = SameSiteMode.Lax;
                cookie.ExpireTimeSpan = IdleTimeout;
                cookie.SlidingExpiration = true;
                cookie.LoginPath = SignInPath;
                cookie.ReturnUrlParameter = ReturnUrlParameter;
                cookie.Events.OnSigningIn = SessionCookie.MarkAsync;
                cookie.Events.OnCheckSlidingExpiration = SessionCookie.CheckSlidingAsync;
                cookie.Events.OnValidatePrincipal = context => SessionCookie.ValidateAsync(context, Sessions.ValidateAsync);

                // APIs answer 401 instead of redirecting to the sign-in page.
                var redirectToLogin = cookie.Events.OnRedirectToLogin;
                cookie.Events.OnRedirectToLogin = context =>
                {
                    if (context.Request.Path.StartsWithSegments("/api"))
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }

                    return redirectToLogin(context);
                };

                // Signed in but not allowed: a plain 403 (pages show the status page), not a redirect to a separate page.
                cookie.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            });

        builder.Services.AddSingleton(new SignInHooks());
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, GroupPolicyProvider>();
        builder.Services.AddSingleton<IAuthorizationHandler, GroupRequirementHandler>();
        builder.Services.AddScoped<AuthenticationStateProvider, SessionRevalidation>();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddSingleton<SessionTouches>();
        builder.Services.AddHostedService(services => services.GetRequiredService<SessionTouches>());
    }

    /// <summary>
    /// The shared <see cref="Auth.SignInHooks"/>, for a feature's <c>Add&lt;Feature&gt;</c> to register its buttons and hooks:
    /// <c>builder.SignInHooks().OnSignedIn(...)</c>. Call after <see cref="AddHomePortAuth"/>.
    /// </summary>
    public static SignInHooks SignInHooks(this WebApplicationBuilder builder) =>
        builder.Services.LastOrDefault(service => service.ServiceType == typeof(SignInHooks))?.ImplementationInstance as SignInHooks
        ?? throw new InvalidOperationException("Call AddHomePortAuth before registering sign-in hooks.");
}