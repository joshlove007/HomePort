using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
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
}
