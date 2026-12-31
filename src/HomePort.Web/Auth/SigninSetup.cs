using Microsoft.AspNetCore.Authentication;

namespace HomePort.Web.Auth;

/// <summary>
/// Password sign-in, two-factor codes, LDAP, the sign-in page's settings and background photo
/// (<see cref="SigninBackground"/>), and the Organizr-compatible session
/// (cookie, API key). The page is <c>Components/Portal/SignIn.razor</c>; compat routes are in <c>Compat/</c>.
/// Sign-out is <c>POST /signout</c> (Auth/SignOutEndpoints.cs); the compat cookie is cleared by a signing-out hook.
/// </summary>
internal static class SigninSetup
{
    public static void AddHomePortSignin(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        services.AddSingleton(provider => LdapCertificateAuthority.ForDataPath(provider.GetRequiredService<Hosting.HomePortOptions>().ResolvedDataPath));
        services.AddSingleton<LdapGateway>();
        services.AddSingleton<SignInThrottle>();
        services.AddSingleton<TwoFactorPending>();
        services.AddSingleton(new SignInReturnHosts());
        services.AddScoped<LdapDirectory>();
        services.AddScoped<PasswordSignIn>();
        services.AddSingleton<LocalSignInLimits>();
        services.AddScoped<LocalSignIn>();
        services.AddScoped<CompatKeys>();
        services.AddScoped<SigninBackground>();

        // Requests are authenticated by the HomePort cookie or, failing that, the compat cookie; everything else
        // (challenge, sign-in, sign-out) stays with the HomePort cookie scheme.
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, CompatAuthenticationHandler>(CompatAuthenticationHandler.SchemeName, null);
        services.Configure<AuthenticationOptions>(options => options.DefaultAuthenticateScheme = CompatAuthenticationHandler.SchemeName);

        CompatSession.Register(builder.SignInHooks());
    }

    /// <summary>
    /// The shared <see cref="Auth.SignInReturnHosts"/>, for a feature that protects other hosts (a gate) to say people may
    /// be sent back there after signing in. Call after <see cref="AddHomePortSignin"/>.
    /// </summary>
    public static SignInReturnHosts SignInReturnHosts(this WebApplicationBuilder builder) =>
        builder.Services.LastOrDefault(service => service.ServiceType == typeof(SignInReturnHosts))?.ImplementationInstance as SignInReturnHosts
        ?? throw new InvalidOperationException("Call AddHomePortSignin before registering return hosts.");
}
