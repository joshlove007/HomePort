using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>Whether and how HomePort follows SHIP at one moment (<see cref="ShipMode.NowAsync"/>).</summary>
/// <param name="Address">Null while it's off, and when what's stored can't be read.</param>
/// <param name="Providers">Those that point at that SHIP, the one people sign in through first.</param>
/// <param name="CanSignIn">Whether one of them is switched on.</param>
internal sealed record ShipNow(bool On, string? Address, IReadOnlyList<string> Providers, bool CanSignIn)
{
    internal const string SwitchedOff = "Sign-in with SHIP is switched off, so only the Local account could get in. Turn it on in the SHIP sign-in settings.";

    /// <inheritdoc cref="ShipMode.ProviderIdAsync" />
    public string? ProviderId => Providers is [var first, ..] ? first : null;

    /// <inheritdoc cref="ShipMode.AddressProblemAsync" />
    public string? Problem =>
        !On || CanSignIn ? null
            : ProviderId is not null ? SwitchedOff
            : $"HomePort follows SHIP at {Address ?? "no address"}, but SHIP sign-in is set up for another address or not at all, so nobody can sign in with SHIP. " +
              "Set that address in the SHIP sign-in settings again. If SHIP moved, stop following it, change the address and start following it again.";

    /// <inheritdoc cref="ShipMode.IsShipAsync" />
    public bool IsShip(string providerId, string issuer) => string.Equals(Address, issuer, StringComparison.Ordinal) && Providers.Contains(providerId);

    /// <inheritdoc cref="ShipMode.SecondStepCountsAsync" />
    public bool SecondStepCounts(string providerId, string? issuer, OidcProviderSettings provider) =>
        On ? issuer is not null && IsShip(providerId, issuer) : provider.TrustProviderTwoFactor;
}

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

    public static readonly AdminError DeleteInShip = Refused("This person comes from SHIP and would be added again. Take away their access in SHIP first.");

    public static readonly AdminError KeepLocalAccount = Refused("The Local account is the way in when SHIP can't be reached. It can only be deleted while HomePort doesn't take its people from SHIP.");

    public const string OnlyShip = "While HomePort takes its people from SHIP, they only sign in with SHIP, so this wouldn't change anything. Change how they sign in once that's off.";

    public const string NoImport = "HomePort takes its people from SHIP, so an import can't add or change accounts. Turn that off first (Single sign-on, Users and groups from SHIP).";

    /// <summary>
    /// All of it as it's saved now, for whoever needs more than one answer: they go together, and it's read once.
    /// <paramref name="config"/> is the sign-in settings when they were read just before. Not for keeping: ask again the next time.
    /// </summary>
    public static async Task<ShipNow> NowAsync(HomePortDb db, CancellationToken cancellationToken, OidcConfig? config = null)
    {
        var settings = await SettingsAsync(db, cancellationToken);
        var on = await IsOnAsync(db, settings, cancellationToken);
        if (settings is not { On: true, Issuer: { } address } || !Uri.TryCreate(ShipSignIn.DiscoveryUrl(address), UriKind.Absolute, out var discovery))
        {
            return new ShipNow(on, settings is { On: true } ? settings.Issuer : null, [], false);
        }

        config ??= await OidcConfig.LoadAsync(new SettingsStore(db, TimeProvider.System), cancellationToken);
        var providers = ProvidersAt(config, discovery);
        return new ShipNow(on, address, providers, providers.Exists(config.IsUsable));
    }

    public static async Task<bool> IsOnAsync(HomePortDb db, CancellationToken cancellationToken) =>
        await IsOnAsync(db, await SettingsAsync(db, cancellationToken), cancellationToken);

    private static async Task<bool> IsOnAsync(HomePortDb db, ShipDirectorySettings? stored, CancellationToken cancellationToken) =>
        stored is { } settings
            ? settings.On
            // They can't be read. Whoever follows SHIP has the Local account to get in with; anybody else would be shut out.
            : await db.Users.AnyAsync(u => u.IsLocalAccount, cancellationToken);

    /// <summary>Whether what's stored about it can't be read.</summary>
    public static async Task<bool> IsUnreadableAsync(HomePortDb db, CancellationToken cancellationToken) => await SettingsAsync(db, cancellationToken) is null;

    /// <summary>
    /// What's stored about it. A <see cref="System.Text.Json.JsonException"/> when that can't be read, also when it doesn't say
    /// whether HomePort follows SHIP while there's a copy of one.
    /// </summary>
    public static async Task<ShipDirectorySettings> StoredAsync(SettingsStore store, CancellationToken cancellationToken)
    {
        var settings = await store.GetAsync<ShipDirectorySettings>(ShipDirectorySettings.Section, cancellationToken);
        return settings.OnUnknown && (await store.GetAsync<ShipDirectoryState>(ShipDirectoryState.Section, cancellationToken)).Issuer is not null
            ? throw new System.Text.Json.JsonException("It isn't known whether HomePort follows SHIP.")
            : settings;
    }

    // Null when what's stored can't be read.
    private static async Task<ShipDirectorySettings?> SettingsAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        try
        {
            return await StoredAsync(new SettingsStore(db, TimeProvider.System), cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether SHIP decides about <paramref name="user"/> now.</summary>
    public static async Task<bool> FollowsAsync(HomePortDb db, User user, CancellationToken cancellationToken) =>
        !user.IsLocalAccount && await IsOnAsync(db, cancellationToken);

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
        await SettingsAsync(db, cancellationToken) is { On: true } settings ? settings.Issuer : null;

    /// <summary>
    /// Whether a sign-in that passed its checks may still start a session: the mode may have been turned on while somebody
    /// was typing a code. <paramref name="providerId"/> and <paramref name="issuer"/> are null for a password.
    /// </summary>
    public static async Task<bool> MayFinishAsync(HomePortDb db, User user, string? providerId, string? issuer, CancellationToken cancellationToken) =>
        !await FollowsAsync(db, user, cancellationToken) ||
        (providerId is not null && issuer is not null && await IsShipAsync(db, providerId, issuer, cancellationToken));

    /// <summary>
    /// Whether a token of <paramref name="providerId"/> that says it's from <paramref name="issuer"/> is from the SHIP that
    /// HomePort follows. The saved address decides, exactly, and never what a provider is called: the ids are all that
    /// counts at sign-in, and only that SHIP may say them.
    /// </summary>
    public static async Task<bool> IsShipAsync(HomePortDb db, string providerId, string issuer, CancellationToken cancellationToken) =>
        (await NowAsync(db, cancellationToken)).IsShip(providerId, issuer);

    /// <summary>
    /// Whether a second step done at this provider counts here: signing in, checking again and confirming a sensitive action
    /// all ask this. Normally that's the provider's own switch. While HomePort follows SHIP, that SHIP's always counts,
    /// whatever the switch says, and nobody else's does.
    /// </summary>
    public static async Task<bool> SecondStepCountsAsync(HomePortDb db, string providerId, string? issuer, OidcProviderSettings provider, CancellationToken cancellationToken) =>
        (await NowAsync(db, cancellationToken)).SecondStepCounts(providerId, issuer, provider);

    /// <summary>What SHIP calls a second step, in <c>acr_values</c> and in <c>acr</c>. Every SHIP uses the same word.</summary>
    public const string SecondStepAcr = "mfa";

    /// <summary>
    /// While HomePort follows SHIP, that SHIP is asked for a second step in its own word, whatever the provider's setting
    /// says: with an empty or wrong one, no Admin who needs a second step could get in. The setting itself stays as it is.
    /// </summary>
    public static async Task UseSecondStepAcrAsync(HomePortDb db, string providerId, OidcProviderSettings provider, CancellationToken cancellationToken)
    {
        if ((await ProviderIdsAsync(db, cancellationToken)).Contains(providerId))
        {
            provider.TwoFactorAcr = SecondStepAcr;
        }
    }

    /// <summary>Whether the SHIP at <paramref name="address"/> says it can be asked for a second step. An older one doesn't.</summary>
    public static async Task<bool> CanAskSecondStepAsync(OidcHttp http, string address, CancellationToken cancellationToken)
    {
        try
        {
            // Fresh: SHIP may have been updated a moment ago because of this.
            return (await http.GetDiscoveryAsync(ShipSignIn.DiscoveryUrl(address), fresh: true, cancellationToken)).AcrValuesSupported?.Contains(SecondStepAcr, StringComparer.Ordinal) == true;
        }
        catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException or OidcConfigurationException or OidcSignInException or InvalidOperationException
            or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// For a SHIP at <paramref name="address"/> that can't be asked for a second step: who needs one, and who has a HomePort
    /// code, which is the only other way HomePort knows of. Null when nobody needs one.
    /// </summary>
    public static async Task<ShipOnlyByCode?> OnlyByCodeAsync(HomePortDb db, string address, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(new SettingsStore(db, TimeProvider.System), cancellationToken);
        if (await ProviderIdAtAsync(db, address, cancellationToken) is not { } provider || config.GetProvider(provider).TwoFactor is not { } rule || !OidcAssurance.Requires(rule, GroupLevels.Admin))
        {
            return null;
        }

        var stored = await db.Secrets.AsNoTracking().Where(s => s.Name.StartsWith("users.")).Select(s => s.Name).ToHashSetAsync(cancellationToken);
        return new(rule, (await db.Users.AsNoTracking().Select(u => u.Id).ToListAsync(cancellationToken)).Where(id => stored.Contains(PasswordSignIn.TotpSecretName(id))).ToHashSet());
    }

    /// <summary>Whether a saved link is to SHIP, also one from an address it had before: the same links <see cref="ShipTies"/> goes by.</summary>
    public static async Task<bool> HasShipLinkAsync(HomePortDb db, IEnumerable<ExternalLogin> links, CancellationToken cancellationToken)
    {
        var now = await NowAsync(db, cancellationToken);
        return now.Address is { } address && links.Any(l => l.Issuer == address || l.Provider == OidcPresets.Ship || now.Providers.Contains(l.Provider));
    }

    /// <summary>The providers that point at the SHIP HomePort follows, the one people sign in through first. Empty while it's off.</summary>
    public static async Task<IReadOnlyList<string>> ProviderIdsAsync(HomePortDb db, CancellationToken cancellationToken) =>
        (await NowAsync(db, cancellationToken)).Providers;

    /// <summary>The providers that point at the SHIP at <paramref name="address"/>, also before HomePort follows it.</summary>
    public static async Task<IReadOnlyList<string>> ProviderIdsAtAsync(HomePortDb db, string address, CancellationToken cancellationToken) =>
        Uri.TryCreate(ShipSignIn.DiscoveryUrl(address), UriKind.Absolute, out var discovery)
            ? ProvidersAt(await OidcConfig.LoadAsync(new SettingsStore(db, TimeProvider.System), cancellationToken), discovery) : [];

    /// <summary>Why nobody could sign in with the SHIP at <paramref name="address"/>, or null: single sign-on or its provider is switched off.</summary>
    public static async Task<string?> SignInProblemAsync(HomePortDb db, string address, CancellationToken cancellationToken) =>
        await ProviderIdAtAsync(db, address, cancellationToken) is not null ? null : ShipNow.SwitchedOff;

    /// <summary>The provider people sign in to the SHIP at <paramref name="address"/> with, or null while none is on.</summary>
    public static async Task<string?> ProviderIdAtAsync(HomePortDb db, string address, CancellationToken cancellationToken)
    {
        var config = await OidcConfig.LoadAsync(new SettingsStore(db, TimeProvider.System), cancellationToken);
        return Uri.TryCreate(ShipSignIn.DiscoveryUrl(address), UriKind.Absolute, out var discovery) ? ProvidersAt(config, discovery).Find(config.IsUsable) : null;
    }

    private static List<string> ProvidersAt(OidcConfig config, Uri discovery) =>
        [
            .. OidcPresets.All.Select(preset => (preset.Id, Settings: config.GetProvider(preset.Id), Url: preset.DiscoveryUrlFor(config.GetProvider(preset.Id))))
                .Where(p => !string.IsNullOrWhiteSpace(p.Settings.ClientId) && Uri.TryCreate(p.Url, UriKind.Absolute, out var url) && url == discovery)
                .OrderByDescending(p => p.Settings.Enabled).ThenByDescending(p => p.Id == OidcPresets.Ship)
                .Select(p => p.Id),
        ];

    /// <summary>The provider people sign in with SHIP through, or null when none points at the SHIP HomePort follows.</summary>
    public static async Task<string?> ProviderIdAsync(HomePortDb db, CancellationToken cancellationToken) =>
        (await NowAsync(db, cancellationToken)).ProviderId;

    /// <summary>What to fix when nobody can sign in with SHIP, or null: it's switched off, or its address isn't the one HomePort follows.</summary>
    public static async Task<string?> AddressProblemAsync(HomePortDb db, CancellationToken cancellationToken) =>
        (await NowAsync(db, cancellationToken)).Problem;

    /// <summary>
    /// Why SHIP blocked an account, for the Users page: without SHIP's name where the reason is clear without it. Deleted
    /// says where, because the account is still here.
    /// </summary>
    public static string Shown(string reason) => reason switch
    {
        ShipReasons.Disabled => "Disabled",
        ShipReasons.NoGroup => "Not in a linked group",
        _ => Describe(reason),
    };

    /// <summary>Why SHIP blocked an account, for the audit log and messages.</summary>
    public static string Describe(string reason) => reason switch
    {
        ShipReasons.Disabled => "Disabled in SHIP",
        ShipReasons.Deleted => "Deleted in SHIP",
        ShipReasons.OutOfScope => "SHIP no longer shares this person with HomePort",
        ShipReasons.Missing => "No longer in SHIP's list",
        ShipReasons.NoGroup => "Not in a linked group in SHIP",
        ShipReasons.TurnedOff => "Blocked when HomePort stopped following SHIP",
        ShipReasons.Unmatched => "No one in SHIP matches this account",
        _ => "Blocked by SHIP",
    };

    private static AdminError Refused(string message) => new(StatusCodes.Status409Conflict, message, Code: Code);
}
