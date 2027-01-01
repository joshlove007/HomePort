using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Homepage.Widgets.Donate;

/// <summary>
/// The tag on the Stripe checkouts a signed-in person makes (<c>client_reference_id</c> and <c>metadata[homeport_donor]</c>),
/// and the only thing their donation history is matched by: <c>homeport-&lt;install&gt;-&lt;donor&gt;</c>. Both parts are
/// random and never reused. The donor id lives on the user's row (<see cref="User.DonorId"/>), so a deleted account's id
/// goes with it and the importer clears it when it gives the row to someone new; the install id (settings section
/// <see cref="InstallSection"/>) keeps two HomePorts sharing a Stripe account apart. Never the user id (rows get reused)
/// or the email (people can change it).
/// </summary>
internal static class DonorTags
{
    public const string InstallSection = "homepage.donate.install";

    /// <summary>The caller's tag; null for guests and the API key, and for people who never donated unless <paramref name="create"/>.</summary>
    public static async Task<string?> ForCallerAsync(HttpContext http, bool create)
    {
        if (CurrentUser.From(http).Id is not { } userId)
        {
            return null;
        }

        var services = http.RequestServices;
        var db = services.GetRequiredService<HomePortDb>();
        var cancellationToken = http.RequestAborted;
        var donor = await DonorIdAsync(db, userId, cancellationToken);
        if (donor is null && create)
        {
            // Only fills an empty one, so two first donations at once agree on the id. Not an access change: no AccessChanged.
            await db.Users.Where(user => user.Id == userId && user.DonorId == null)
                .ExecuteUpdateAsync(set => set.SetProperty(user => user.DonorId, NewId()), cancellationToken);
            donor = await DonorIdAsync(db, userId, cancellationToken);
        }

        if (donor is null)
        {
            return null;
        }

        var install = await InstallIdAsync(db, services.GetRequiredService<SettingsStore>(), create, cancellationToken);
        return install is null ? null : $"homeport-{install}-{donor}";
    }

    private static Task<string?> DonorIdAsync(HomePortDb db, int userId, CancellationToken cancellationToken) =>
        db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.DonorId).FirstOrDefaultAsync(cancellationToken);

    private static async Task<string?> InstallIdAsync(HomePortDb db, SettingsStore settings, bool create, CancellationToken cancellationToken)
    {
        var install = await settings.GetAsync<DonateInstall>(InstallSection, cancellationToken);
        if (install.Id.Length > 0 || !create)
        {
            return install.Id.Length > 0 ? install.Id : null;
        }

        // In one write transaction, so two first donations at once can't each save an id of their own.
        await AdminWrite.RunUpkeepAsync(db, async () =>
        {
            if ((await settings.GetAsync<DonateInstall>(InstallSection, cancellationToken)).Id.Length == 0)
            {
                await settings.SaveAsync(InstallSection, new DonateInstall { Id = NewId() }, cancellationToken);
            }

            return null;
        }, cancellationToken);
        return (await settings.GetAsync<DonateInstall>(InstallSection, cancellationToken)).Id;
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private sealed class DonateInstall
    {
        public string Id { get; set; } = string.Empty;
    }
}
