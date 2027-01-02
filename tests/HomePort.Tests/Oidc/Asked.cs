using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Saves single sign-on settings as the pages do: with a yes to the question about admin rights, when there is one.</summary>
internal static class Asked
{
    public static async Task<string?> SaveGlobalAsync(IServiceScopeFactory scopes, CurrentUser caller, OidcSettings form, Confirmation confirmation, CancellationToken cancellationToken) =>
        await OidcAdminActions.SaveGlobalAsync(scopes, caller, form, null, confirmation, cancellationToken,
            await OidcAdminRights.QuestionAsync(scopes, now => OidcAdminRights.WithShared(now, form), cancellationToken));

    public static async Task<string?> SaveProviderAsync(
        IServiceScopeFactory scopes, CurrentUser caller, string providerId, OidcProviderSettings form, string? secret, Confirmation confirmation, CancellationToken cancellationToken,
        Action<IReadOnlyList<string>>? forgotten = null, OidcProviderSettings? loaded = null) =>
        await OidcAdminActions.SaveProviderAsync(scopes, caller, providerId, form, secret, confirmation, cancellationToken, forgotten, loaded,
            await OidcAdminRights.QuestionAsync(scopes, now => now.With(providerId, OidcAdminRights.AsSaved(OidcPresets.Find(providerId)!, now.GetProvider(providerId), form, now.Global, loaded)), cancellationToken));
}
