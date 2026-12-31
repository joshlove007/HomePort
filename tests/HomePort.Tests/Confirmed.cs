using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>A caller on an admin page who has just confirmed it's them (<see cref="SignInProof"/>), for one change.</summary>
internal static class Confirmed
{
    public static CurrentUser Caller(IServiceProvider services, User user, int? level = null)
    {
        var session = "confirmed-" + Guid.NewGuid().ToString("N");
        SignInProof.RememberPassword(services, session, user.SecurityStamp);
        return new CurrentUser(user.Id, user.Username, level ?? user.GroupId, session);
    }

    /// <summary>For a test about something else, whose change may ask: the person has confirmed it's them.</summary>
    public static Task<AdminError?> Done(CancellationToken cancellationToken) => Task.FromResult<AdminError?>(null);

    /// <summary>As <see cref="Done"/>, for what takes a <see cref="Confirmation"/>.</summary>
    public static Confirmation Passed => Confirmation.Noting(() => { });

    /// <summary>An admin page's call by somebody who has confirmed it's them.</summary>
    public static AdminCall Call(IServiceProvider services, CurrentUser caller) => AdminCall.ForPage(services, caller) with { Confirmation = Passed };

    /// <summary>The caller has just confirmed it's them again, in the session they have. Returns the code to send: none.</summary>
    public static string? Again(IServiceProvider services, CurrentUser caller)
    {
        using var scope = services.CreateScope();
        var stamp = scope.ServiceProvider.GetRequiredService<HomePortDb>().Users.Where(u => u.Id == caller.Id).Select(u => u.SecurityStamp).Single();
        SignInProof.RememberPassword(services, caller.SessionId!, stamp);
        return null;
    }

    /// <summary>As <see cref="Again"/>, for the settings that take a <see cref="Confirmation"/>.</summary>
    public static Confirmation Settings(IServiceScopeFactory scopes, CurrentUser caller)
    {
        using var scope = scopes.CreateScope();
        return new Confirmation(Again(scope.ServiceProvider, caller));
    }

    public static AdminCall Page(IServiceProvider services, User user) => AdminCall.ForPage(services, Caller(services, user));

    /// <summary>A script token made on the API tokens page.</summary>
    public static Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> TokenAsync(
        IServiceProvider services, User user, string? name, int days, IEnumerable<string> scopes, CancellationToken cancellationToken) =>
        ApiTokensAdmin.CreateAsync(Page(services, user), new ApiTokensAdmin.TokenRequest(name, days, [.. scopes]), cancellationToken);

    /// <summary>A signed-in browser whose person confirms it's them before every <c>PUT /api/v2/config</c> and every change to <c>/api/v2/tabs</c>.</summary>
    public static async Task<HttpClient> ClientAsync(WebApplicationFactory<Program> app, User user, Uri? baseAddress = null)
    {
        var client = app.CreateDefaultClient(baseAddress ?? new Uri("http://localhost"), new CookieContainerHandler(), new ConfirmingHandler(app.Services, user.Id));
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return client;
    }

    private sealed class ConfirmingHandler(IServiceProvider services, int userId) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if ((request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath == "/api/v2/config") ||
                (request.Method != HttpMethod.Get && request.RequestUri!.AbsolutePath.StartsWith("/api/v2/tabs", StringComparison.Ordinal)))
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
                var stamp = await db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync(cancellationToken);
                foreach (var session in await db.Sessions.Where(x => x.UserId == userId).Select(x => x.Id).ToListAsync(cancellationToken))
                {
                    SignInProof.RememberPassword(services, session, stamp);
                }
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
