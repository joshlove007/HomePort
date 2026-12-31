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

    public static AdminCall Page(IServiceProvider services, User user) => AdminCall.ForPage(services, Caller(services, user));

    /// <summary>A script token made on the API tokens page.</summary>
    public static Task<(ApiTokenRules.NewApiToken? Created, AdminError? Error)> TokenAsync(
        IServiceProvider services, User user, string? name, int days, IEnumerable<string> scopes, CancellationToken cancellationToken) =>
        ApiTokensAdmin.CreateAsync(Page(services, user), new ApiTokensAdmin.TokenRequest(name, days, [.. scopes]), cancellationToken);

    /// <summary>A signed-in browser whose person confirms it's them before every <c>PUT /api/v2/config</c>.</summary>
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
            if (request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath == "/api/v2/config")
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
