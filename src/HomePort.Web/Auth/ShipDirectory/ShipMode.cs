using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// What changes for accounts while HomePort follows SHIP: SHIP decides who there is, their names and their level, and
/// people sign in with SHIP only. The Local account is the one exception to all of it.
/// </summary>
internal static class ShipMode
{
    public const string Label = "SHIP";

    public const string PagePath = "/admin/oidc/ship/people";

    /// <summary>The source of a managed field (<see cref="Users.Identity.ManagedField"/>), next to the directory's and the providers' keys.</summary>
    public const string SourceKey = "ship-directory";

    /// <summary>The refusals below, for callers that show their own words.</summary>
    public const string Code = "ship.managed";

    public static readonly AdminError AddInShip = Refused("People come from SHIP. Add them there and put them in one of the linked groups.");

    public static readonly AdminError LevelFromShip = Refused("The level comes from their groups in SHIP. Change it there.");

    public static readonly AdminError PasswordInShip = Refused("They sign in with SHIP, so a HomePort password wouldn't work. Change their password in SHIP.");

    public static readonly AdminError BlockedInShip = Refused("SHIP gives this account no access, so it can't be turned on here. Change that in SHIP.");

    public static readonly AdminError DeleteInShip = Refused("This person comes from SHIP and would be added again. Take away their access in SHIP first.");

    public static readonly AdminError KeepLocalAccount = Refused("The Local account is the way in when SHIP can't be reached. It can only be deleted while HomePort doesn't take its people from SHIP.");

    public const string OnlyShip = "While HomePort takes its people from SHIP, they only sign in with SHIP, so this wouldn't change anything. Change how they sign in once that's off.";

    public const string NoImport = "HomePort takes its people from SHIP, so an import can't add or change accounts. Turn that off first (Single sign-on, Users and groups from SHIP).";

    public static async Task<bool> IsOnAsync(HomePortDb db, CancellationToken cancellationToken) =>
        (await new SettingsStore(db, TimeProvider.System).GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken)).On;

    /// <summary>Whether SHIP decides about <paramref name="user"/> now.</summary>
    public static async Task<bool> FollowsAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        !user.IsLocalAccount && await IsOnAsync(db, cancellationToken);

    /// <summary>Whether SHIP is why account <paramref name="userId"/> is disabled, so nobody turns it on by hand.</summary>
    public static async Task<bool> IsBlockedAsync(HomePortDb db, int userId, CancellationToken cancellationToken) =>
        await IsOnAsync(db, cancellationToken) && await db.ShipAccounts.AnyAsync(a => a.UserId == userId && a.BlockedReason != null, cancellationToken);

    /// <summary>
    /// Why <paramref name="user"/> can't be deleted while HomePort follows SHIP, or null. Somebody SHIP still gives access
    /// would come back a minute later, also when an Admin had blocked them here by hand.
    /// </summary>
    public static async Task<AdminError?> CheckDeleteAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        !await IsOnAsync(db, cancellationToken) ? null
        : user.IsLocalAccount ? KeepLocalAccount
        : await db.ShipAccounts.AnyAsync(a => a.UserId == user.Id && a.ShipId != null && a.BlockedReason == null, cancellationToken) ? DeleteInShip
        : null;

    /// <summary>Where "do this in SHIP" leads (SHIP's address), or null when HomePort doesn't follow it. Pages show it with <c>InShip</c>.</summary>
    public static async Task<string?> AddressAsync(HomePortDb db, CancellationToken cancellationToken) =>
        await new SettingsStore(db, TimeProvider.System).GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken) is { On: true } settings ? settings.Issuer : null;

    /// <summary>
    /// Whether a sign-in that passed its checks may still start a session: the mode may have been turned on while somebody
    /// was typing a code. <paramref name="providerId"/> is null for a password.
    /// </summary>
    public static async Task<bool> MayFinishAsync(HomePortDb db, User user, string? providerId, CancellationToken cancellationToken) =>
        !await FollowsAsync(db, user, cancellationToken) ||
        (providerId is not null && await IsShipAsync(db, providerId, cancellationToken));

    /// <summary>Whether <paramref name="providerId"/> is the SHIP that HomePort follows now.</summary>
    public static async Task<bool> IsShipAsync(HomePortDb db, string providerId, CancellationToken cancellationToken) =>
        await IsOnAsync(db, cancellationToken) && await ProviderIdAsync(db, new SettingsStore(db, TimeProvider.System), cancellationToken) == providerId;

    /// <summary>The provider people sign in with SHIP through, or null when it isn't set up.</summary>
    public static async Task<string?> ProviderIdAsync(HomePortDb db, SettingsStore store, CancellationToken cancellationToken) =>
        ShipSignIn.Find(await OidcConfig.LoadAsync(store, cancellationToken), await ShipSignIn.AddressesAsync(db, store, cancellationToken))?.Id;

    /// <summary>Why SHIP blocked an account, for the Users page.</summary>
    public static string Describe(string reason) => reason switch
    {
        ShipReasons.Disabled => "Disabled in SHIP",
        ShipReasons.Deleted => "Deleted in SHIP",
        ShipReasons.OutOfScope => "SHIP no longer shares this person with HomePort",
        ShipReasons.Missing => "No longer in SHIP's list",
        ShipReasons.NoGroup => "Not in a linked group in SHIP",
        ShipReasons.Unmatched => "No one in SHIP matches this account",
        _ => "Blocked by SHIP",
    };

    private static AdminError Refused(string message) => new(StatusCodes.Status409Conflict, message, Code: Code);
}
