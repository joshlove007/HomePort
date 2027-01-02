using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Components.Portal;

internal sealed record AccountSignIn(string Label, string Icon);

/// <summary>The ways someone signs in to HomePort, as the account pages show them: password, directory, single sign-on providers.</summary>
internal static class AccountSignIns
{
    public static async Task<IReadOnlyList<AccountSignIn>> ListAsync(IServiceProvider services, User user, LdapSettings ldap, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var links = await db.ExternalLogins.AsNoTracking().Where(l => l.UserId == user.Id).Select(l => l.Provider).ToListAsync(cancellationToken);
        var methods = new List<AccountSignIn>();
        var directoryLinked = links.Contains(ExternalLoginKinds.Directory);
        var oidc = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var now = await ShipMode.NowAsync(db, cancellationToken, oidc);
        var following = !user.IsLocalAccount && now.On;
        if (!following && PasswordChange.Offer(user, ldap, directoryLinked) == PasswordChangeOffer.Available)
        {
            methods.Add(new("Password", MudBlazor.Icons.Material.Outlined.Password));
        }

        if (!following && ldap.UsedForSignIn && (user.AuthSource == DirectoryIdentity.Provider || directoryLinked))
        {
            methods.Add(new("Directory", MudBlazor.Icons.Material.Outlined.Domain));
        }

        var ship = following && (await ShipTies.LoadAsync(db, cancellationToken, now)).CanSignIn(user.Id) ? now.ProviderId : null;
        foreach (var provider in following ? new[] { ship }.OfType<string>() : links.Where(ExternalLoginKinds.IsSso).Distinct(StringComparer.Ordinal))
        {
            if (oidc.IsUsable(provider) && OidcPresets.Find(provider) is { } preset)
            {
                methods.Add(new(preset.NameFor(oidc.GetProvider(preset.Id)), MudBlazor.Icons.Material.Outlined.Login));
            }
        }

        return methods;
    }
}
