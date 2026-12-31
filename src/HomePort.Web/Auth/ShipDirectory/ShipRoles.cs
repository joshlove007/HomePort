using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Who SHIP called one of its admins (<c>ship_roles</c>) at their latest sign-in while HomePort follows it. It only decides
/// which buttons to show: SHIP checks everybody itself, so an old answer opens nothing.
/// </summary>
internal sealed class ShipRoles
{
    public const string Section = "shipDirectoryRoles";

    /// <summary>By account id. Nobody is in it before they signed in with SHIP.</summary>
    public Dictionary<int, bool> Admins { get; set; } = [];

    public static async Task<bool?> IsAdminAsync(HomePortDb db, int? userId, CancellationToken cancellationToken) =>
        userId is { } id && (await LoadAsync(db, cancellationToken)).Admins.TryGetValue(id, out var admin) ? admin : null;

    public static async Task RememberAsync(HomePortDb db, int userId, JsonElement claims, CancellationToken cancellationToken)
    {
        var admin = OidcIdentity.GroupValues(claims, "ship_roles").Contains("admin");
        if (await IsAdminAsync(db, userId, cancellationToken) == admin)
        {
            return;
        }

        await AdminWrite.RunAsync(db, async () =>
        {
            var roles = await LoadAsync(db, cancellationToken);
            roles.Admins[userId] = admin;
            await new SettingsStore(db, TimeProvider.System).SaveAsync(Section, roles, cancellationToken);
            return null;
        }, cancellationToken);
    }

    private static Task<ShipRoles> LoadAsync(HomePortDb db, CancellationToken cancellationToken) =>
        new SettingsStore(db, TimeProvider.System).GetAsync<ShipRoles>(Section, cancellationToken);
}
