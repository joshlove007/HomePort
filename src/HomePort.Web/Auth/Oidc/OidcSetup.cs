using HomePort.Data;

namespace HomePort.Web.Auth.Oidc;

/// <summary>OpenID Connect sign-in: Entra ID, Synology SSO Server and other providers (docs/spec/auth-and-sso.md §6).</summary>
internal static class OidcSetup
{
    /// <summary>Set at sign-out so the sign-in page doesn't send the browser straight back to the provider (spec §6.3).</summary>
    public const string NoRedirectCookie = "homeport_sso_noredirect";

    public static void AddHomePortOidc(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<EntraCertificate>();
        builder.Services.AddSingleton<OidcConsumedStates>(services => new OidcConsumedStates(services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<OidcSlots>();
        builder.Services.AddSingleton(new OidcReturnUrls());
        builder.Services.AddSingleton<OidcRecheckAttempts>(_ => new OidcRecheckAttempts());
        builder.Services.AddSingleton<OidcLogoutReplay>(services => new OidcLogoutReplay(services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<OidcSignInTimes>();
        builder.Services.AddSingleton<OidcRecentLogouts>(services => new OidcRecentLogouts(services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<OidcLogoutLimiter>(services => new OidcLogoutLimiter(services.GetRequiredService<TimeProvider>()));
        builder.Services.AddOidcHttp();
        ShipDirectory.ShipFeed.Add(builder.Services);
        ShipDirectory.ShipSync.Add(builder.Services);
        ShipDirectory.ShipActivity.Add(builder.Services);

        var hooks = builder.SignInHooks();
        hooks.AddButtons(ButtonsAsync);
        hooks.OnSigningOut((http, _, _) =>
        {
            StayOnSignInPage(http);
            // However they signed in: somebody may be signed in to SHIP in this browser all the same.
            OidcChooser.Ended(http);
            return Task.CompletedTask;
        });
    }

    /// <summary>The sign-in page doesn't go on to a provider by itself until the next single sign-on.</summary>
    internal static void StayOnSignInPage(HttpContext http) =>
        FlowCookies.Append(http, NoRedirectCookie, "1", new CookieOptions { Path = "/", HttpOnly = true, Secure = http.Request.IsHttps, SameSite = SameSiteMode.Lax, IsEssential = true });

    /// <summary>The identity provider client (and the cache it keeps discovery documents in), also for the admin command.</summary>
    public static void AddOidcHttp(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddHttpClient<OidcHttp>(client =>
        {
            client.Timeout = OidcHttp.Timeout;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
        });
        OidcSignOutProbe.Add(services);
    }

    /// <summary>One button per usable provider. A return URL (<c>rd</c>) on the sign-in page is passed along.</summary>
    private static async Task<IEnumerable<SignInButton>> ButtonsAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken);
        var returnUrl = http.Request.Query[AuthSetup.ReturnUrlParameter].ToString();
        var suffix = OidcFlow.IsLocalPath(returnUrl) ? $"?{AuthSetup.ReturnUrlParameter}={Uri.EscapeDataString(returnUrl)}" : string.Empty;
        var usable = config.UsableProviders().ToList();
        var ship = usable.Count == 0 ? null : ShipSignIn.Find(config, await ShipSignIn.AddressesAsync(
            http.RequestServices.GetRequiredService<HomePortDb>(), http.RequestServices.GetRequiredService<SettingsStore>(), cancellationToken));
        return usable
            .Select(p =>
            {
                var button = new SignInButton($"oidc:{p.Preset.Id}", $"Sign in with {p.Preset.NameFor(p.Settings)}", OidcFlow.AuthorizePath(p.Preset.Id) + suffix, p.Preset.Order);
                // SHIP set up through another provider (by hand) is still SHIP, first on the page.
                return p.Preset != ship ? button : button with
                {
                    Label = string.IsNullOrWhiteSpace(p.Settings.Name) ? "Sign in with SHIP" : button.Label,
                    Order = OidcPresets.All[0].Order,
                    Logo = ShipSignIn.Logo,
                };
            })
            .ToList();
    }

    /// <summary>
    /// What the sign-in page needs from the OIDC settings: the layout (<c>classic</c> unless a provider is usable) and,
    /// when auto-redirect is on and the browser didn't just sign out, the URL to go to straight away. The page also skips
    /// the redirect for <c>#noredirect</c> and <c>#local</c>, which only the browser sees.
    /// </summary>
    public static async Task<(string Layout, string? AutoRedirectUrl)> GetSignInPageOptionsAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var store = http.RequestServices.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        if (!config.UsableProviders().Any())
        {
            return (OidcSignInPageSettings.LayoutClassic, null);
        }

        var global = config.Global;
        var redirect = global.AutoRedirect && config.IsUsable(global.AutoRedirectProvider) && FlowCookies.Read(http, NoRedirectCookie) is null
            ? OidcFlow.AuthorizePath(global.AutoRedirectProvider.ToLowerInvariant())
            : null;
        return ((await store.GetAsync<OidcSignInPageSettings>(OidcSignInPageSettings.Section, cancellationToken)).Layout, redirect);
    }
}
