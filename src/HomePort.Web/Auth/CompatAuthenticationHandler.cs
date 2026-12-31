using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace HomePort.Web.Auth;

/// <summary>
/// The default way a request is authenticated: the HomePort session cookie, or else the Organizr-compatible
/// <c>organizr_token_&lt;uuid&gt;</c> cookie (what a reverse proxy forwards from an app on another subdomain), unless
/// <see cref="SigninSettings.OrganizrCookieForwardAuthOnly"/> keeps that one for forward auth. Both end
/// up as the same HomePort session principal. It also notes whether the request carried the API key. Challenges,
/// sign-in and sign-out stay with the HomePort cookie scheme.
/// </summary>
internal sealed class CompatAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "HomePort.Any";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        await CompatSession.ResolveApiKeyAsync(Context, Context.RequestAborted);

        var session = await Context.AuthenticateAsync(AuthSetup.Scheme);
        if (session.Succeeded)
        {
            return session;
        }

        // An address on trial has its own sign-in: the old address's cookie may have been read on the network.
        var address = Context.RequestServices.GetRequiredService<Hosting.HomePortOptions>().Address;
        if (address.IsOnTrial(Context) && Address.AddressSnapshot.IsHttps(address.PublicUrl))
        {
            return AuthenticateResult.NoResult();
        }

        if (await CompatSession.FindCookieAsync(Context, Context.RequestAborted) is not { } cookie ||
            await CompatSession.OnlyForForwardAuthAsync(Context, Context.RequestAborted))
        {
            return AuthenticateResult.NoResult();
        }

        var check = await CompatSession.CheckAsync(Context, cookie.Value, Context.RequestAborted);
        var services = Context.RequestServices;
        if (check is { State: CompatSession.TokenState.Locked })
        {
            // A session behind the lock screen keeps its cookie for the unlock (from the browser it was issued to); the
            // caller is a guest meanwhile.
            CompatSession.NoteLocked(Context, check);
            return AuthenticateResult.NoResult();
        }

        if (check is not { State: CompatSession.TokenState.Valid, Session: { } active, SessionId: { } sessionId })
        {
            // Organizr deletes a stale or forged session cookie and treats the caller as a guest.
            CompatCookies.Delete(Context, cookie.Name, alsoHostOnly: true);
            return AuthenticateResult.NoResult();
        }

        if (!SessionCookie.IsUnattended(Request))
        {
            Sessions.Touch(services, sessionId, active, services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
        }
        var principal = Sessions.CreatePrincipal(active.UserId, active.Username, active.GroupId, sessionId);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }
}
