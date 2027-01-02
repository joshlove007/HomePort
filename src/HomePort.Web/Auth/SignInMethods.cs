using System.Collections.Concurrent;
using System.Diagnostics;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth;

/// <summary>
/// Whether an account still has a way to sign in, by the rules sign-in itself applies, so nobody removes their own last
/// one by accident. Counted: a single sign-on link sign-in would accept right now (see <see cref="SsoLinkWorksAsync"/>); a
/// directory link in the configured directory under the account's own user name (Admins and Co-Admins only as directory
/// accounts, auth-and-sso.md §9 item 11); a local password, unless the directory is the only thing checked (<c>external</c>).
/// The last two only while the account's two-factor sign-in, if on, can still be completed. While HomePort follows SHIP
/// only SHIP counts, for whoever <see cref="ShipTies"/> says the account belongs to, and the Local account's password.
/// </summary>
internal static class SignInMethods
{
    /// <summary>
    /// True when <paramref name="user"/> could still sign in without the links in <paramref name="withoutLinkIds"/>. Uses
    /// the database, settings and discovery cache of <paramref name="services"/> (one scope) and the client secret files
    /// <paramref name="files"/> holds; never goes to the network or reads a file, so it may run inside a write transaction.
    /// Call <see cref="PrepareAsync"/> first.
    /// </summary>
    public static Task<bool> HasAnyAsync(
        IServiceProvider services, User user, IReadOnlyCollection<int> withoutLinkIds, SecretFiles files, CancellationToken cancellationToken) =>
        HasAnyAsync(services, user, withoutLinkIds, withoutDirectoryId: false, files, cancellationToken);

    /// <summary>The same, and with <paramref name="withoutDirectoryId"/> also without the id that ties the account to the directory.</summary>
    public static async Task<bool> HasAnyAsync(
        IServiceProvider services, User user, IReadOnlyCollection<int> withoutLinkIds, bool withoutDirectoryId, SecretFiles files, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var settings = services.GetRequiredService<SettingsStore>();
        if (await ShipMode.IsOnAsync(db, cancellationToken))
        {
            return user.IsLocalAccount
                ? !string.IsNullOrEmpty(user.PasswordHash) && await CodeUsableAsync(services.GetRequiredService<SecretStore>(), user, cancellationToken)
                : (await ShipTies.LoadAsync(db, cancellationToken)).Without(user.Id, withoutLinkIds, withoutDirectoryId).CanSignIn(user.Id) &&
                  await ShipWorksAsync(services, db, files, cancellationToken);
        }

        var links = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == user.Id && !withoutLinkIds.Contains(l.Id))
            .ToListAsync(cancellationToken);

        var oidc = await OidcConfig.LoadAsync(settings, cancellationToken);
        var cache = services.GetService<IMemoryCache>();
        var certificates = services.GetService<EntraCertificate>();
        var secrets = services.GetRequiredService<SecretStore>();
        foreach (var link in links.Where(l => ExternalLoginKinds.IsSso(l.Provider)))
        {
            var provider = oidc.GetProvider(link.Provider);
            if (await SsoLinkWorksAsync(oidc, cache, certificates, secrets, files, link, cancellationToken) &&
                await SsoTwoFactorMetAsync(db, secrets, link, provider, await StrictestGroupAsync(db, oidc.Global, provider, user, cancellationToken), user, files, cancellationToken))
            {
                return true;
            }
        }

        var ldap = await settings.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken);
        var issuer = PasswordSignIn.DirectoryIssuer(ldap);
        var subject = PasswordSignIn.DirectorySubject(DirectoryIdentity.NormalizeName(user.Username));
        // What's left of a mapping that couldn't be read may refuse anybody.
        var asksDirectory = ldap is not { UsedForSignIn: true, Groups.Unreadable: true };
        var viaDirectory = asksDirectory && !user.DirectorySignInDisabled && ldap.UsedForSignIn &&
                           (user.GroupId > GroupLevels.CoAdmin || user.AuthSource == DirectoryIdentity.Provider) &&
                           links.Any(l => l.Provider == DirectoryIdentity.Provider && l.Issuer == issuer && l.Subject == subject);
        var viaPassword = (asksDirectory || user.IsLocalAccount || user.DirectorySignInDisabled || user.AuthSource != DirectoryIdentity.Provider) && await HasPasswordAsync(db, user, ldap, cancellationToken);
        // The Local account never signs in without its code.
        return (viaDirectory || viaPassword) &&
               await (user.IsLocalAccount ? CodeUsableAsync(secrets, user, cancellationToken) : TwoFactorUsableAsync(secrets, user, cancellationToken));
    }

    // SHIP sign-in is set up for the SHIP that HomePort follows, by the same rules as any link. Its own second step counts,
    // and whether somebody has one there is for SHIP to say.
    private static async Task<bool> ShipWorksAsync(IServiceProvider services, HomePortDb db, SecretFiles files, CancellationToken cancellationToken)
    {
        var oidc = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var address = await ShipMode.AddressAsync(db, cancellationToken);
        foreach (var provider in await ShipMode.ProviderIdsAsync(db, cancellationToken))
        {
            var link = new ExternalLogin { Provider = provider, Issuer = address!, Subject = string.Empty };
            if (await SsoLinkWorksAsync(oidc, services.GetService<IMemoryCache>(), services.GetService<EntraCertificate>(), services.GetRequiredService<SecretStore>(), files, link, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> HasPasswordAsync(HomePortDb db, User user, LdapSettings ldap, CancellationToken cancellationToken) =>
        !string.IsNullOrEmpty(user.PasswordHash) && await ldap.LocalPasswordWorksAsync(db, user, cancellationToken);

    /// <summary>
    /// Whether <paramref name="user"/> could sign in with nothing but HomePort: a password it keeps itself, and its own
    /// two-factor sign-in, which has to be on.
    /// </summary>
    public static async Task<bool> NeedsOnlyHomePortAsync(IServiceProvider services, User user, CancellationToken cancellationToken) =>
        user is { Locked: false, Disabled: false } &&
        (await ShipMode.IsOnAsync(services.GetRequiredService<HomePortDb>(), cancellationToken)
            ? user.IsLocalAccount && !string.IsNullOrEmpty(user.PasswordHash)
            : await HasPasswordAsync(services.GetRequiredService<HomePortDb>(), user,
                await services.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken), cancellationToken)) &&
        await CodeUsableAsync(services.GetRequiredService<SecretStore>(), user, cancellationToken);

    /// <summary>
    /// A password or directory sign-in also needs the second step when two-factor sign-in is on: a TOTP secret HomePort
    /// can decrypt and use (valid Base32, the key sign-in computes codes with), or a recovery code left (sign-in takes
    /// those when the secret is unusable).
    /// </summary>
    private static async Task<bool> TwoFactorUsableAsync(SecretStore secrets, User user, CancellationToken cancellationToken)
    {
        var name = PasswordSignIn.TotpSecretName(user.Id);
        return !await secrets.ExistsAsync(name, cancellationToken) || await CodeUsableAsync(secrets, user, cancellationToken);
    }

    // Two-factor sign-in is on and can be completed: a recovery code left, or a TOTP secret HomePort can use.
    private static async Task<bool> CodeUsableAsync(SecretStore secrets, User user, CancellationToken cancellationToken)
    {
        var name = PasswordSignIn.TotpSecretName(user.Id);
        return await secrets.ExistsAsync(name, cancellationToken) &&
               (!string.IsNullOrWhiteSpace(user.TotpRecoveryCodes) || Totp.IsUsableSecret(await secrets.GetAsync(name, cancellationToken)));
    }

    /// <summary>
    /// Whether a single sign-on would get past the provider's two-factor rule (<see cref="OidcAssurance.Decide"/>) for
    /// <paramref name="user"/> landing in <paramref name="group"/>. A provider whose own second step isn't trusted asks for
    /// the HomePort code of anyone who has one, so that code must work. Otherwise: nothing asked of them; their HomePort
    /// code, which sign-in falls back to; or, when the provider's own second step is trusted, a sign-in through this very
    /// link (made since it was linked) where the provider proved one. Without any of those the sign-in would be refused,
    /// so the link isn't a way in.
    /// </summary>
    private static async Task<bool> SsoTwoFactorMetAsync(
        HomePortDb db, SecretStore secrets, ExternalLogin link, OidcProviderSettings provider, int group, User user, SecretFiles files, CancellationToken cancellationToken)
    {
        if (!provider.TrustProviderTwoFactor && await secrets.ExistsAsync(PasswordSignIn.TotpSecretName(user.Id), cancellationToken))
        {
            return await CodeUsableAsync(secrets, user, cancellationToken);
        }

        if (!OidcAssurance.Requires(provider.TwoFactor, group) || await CodeUsableAsync(secrets, user, cancellationToken))
        {
            return true;
        }

        // A session from before this link was made proves nothing about it: it may be an earlier, since-replaced identity's.
        var method = OidcSessionInfo.MethodFor(link.Provider);
        var linked = link.Linked;
        return provider.TrustProviderTwoFactor && (files.UnknownCounts ||
               await db.Sessions.AnyAsync(s => s.UserId == user.Id && s.Method == method && s.SecondFactor == OidcAssurance.ByProvider && s.Created >= linked, cancellationToken));
    }

    /// <summary>
    /// The most privileged group a sign-in with <paramref name="provider"/> may put <paramref name="user"/> in: with group
    /// updates on, any group its mapping names, since sign-in applies the two-factor rule after mapping.
    /// </summary>
    private static async Task<int> StrictestGroupAsync(HomePortDb db, OidcSettings global, OidcProviderSettings provider, User user, CancellationToken cancellationToken)
    {
        var mappings = provider.GroupMappings is { Count: > 0 } own ? own : global.GroupMappings;
        var strictest = user.GroupId;
        if (provider.ShouldUpdateGroups(global) && mappings is { Count: > 0 })
        {
            foreach (var group in mappings.Values.Distinct())
            {
                strictest = Math.Min(strictest, await OidcAccounts.GroupAfterMappingAsync(db, global, user, group, true, cancellationToken));
            }
        }

        return strictest;
    }

    /// <summary>
    /// What <see cref="HasAnyAsync"/> needs from outside the database, read before a write transaction (both may wait):
    /// every usable provider's discovery document, into sign-in's cache (a cached one is reused), and whether each
    /// usable provider's client secret file can be read. A provider whose document can't be read is skipped: sign-in
    /// couldn't use it either, so its links don't count.
    /// </summary>
    public static async Task<SecretFiles> PrepareAsync(IServiceScopeFactory scopes, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var config = await OidcConfig.LoadAsync(scope.ServiceProvider.GetRequiredService<SettingsStore>(), cancellationToken);
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        var files = new List<SecretFiles.Read>();
        foreach (var (preset, provider) in config.UsableProviders())
        {
            if (await ReadFileAsync(secrets, preset.Id, provider, cancellationToken) is { } read)
            {
                files.Add(read);
            }
        }

        if (scope.ServiceProvider.GetService<OidcHttp>() is { } oidc)
        {
            await LoadDiscoveryAsync(oidc, config, cancellationToken);
        }

        return new SecretFiles(files);
    }

    /// <summary>
    /// For <see cref="KeepAnAdminWayInAsync"/>: whether the secret files of the providers that are on can be read, without asking
    /// any provider. Before the write lock, since a file can be slow.
    /// </summary>
    /// <param name="submitted">A provider about to be saved, with the file it names then.</param>
    /// <param name="alsoOff">For a change that may switch one on.</param>
    public static async Task<SecretFiles> PrepareSaveAsync(
        IServiceProvider services, CancellationToken cancellationToken, (string Id, OidcProviderSettings Settings)? submitted = null, bool alsoOff = false)
    {
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var secrets = services.GetRequiredService<SecretStore>();
        var providers = OidcPresets.All.Select(preset => (preset.Id, Settings: config.GetProvider(preset.Id))).Where(p => alsoOff || p.Settings.Enabled).ToList();
        if (submitted is { } next)
        {
            providers.Add(next);
        }

        // Together, so several slow ones take no longer than one.
        var reads = await Task.WhenAll(providers.Select(p => ReadFileAsync(secrets, p.Id, p.Settings, cancellationToken)));
        return new(reads.OfType<SecretFiles.Read>(), unknownCounts: true);
    }

    /// <summary>For the whole look at a secret file: its links, opening it and reading it. A network folder can hang at each.</summary>
    private static readonly TimeSpan FileLimit = TimeSpan.FromSeconds(10);

    private static async Task<SecretFiles.Read?> ReadFileAsync(SecretStore secrets, string providerId, OidcProviderSettings provider, CancellationToken cancellationToken)
    {
        if (SecretFileReference(provider) is not { } reference)
        {
            return null;
        }

        // A file reference never goes to the database, so the read may outlive this request.
        return new(providerId, reference, await ReadOnceAsync(
            reference, async () => await secrets.ResolveAsync(OidcProviderSettings.SecretName(providerId), reference, CancellationToken.None) is { Length: > 0 }, FileLimit, cancellationToken));
    }

    private sealed record FileRead(long Started, Lazy<Task<bool>> Readable);

    private static readonly ConcurrentDictionary<string, FileRead> Reading = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="file"/> can be read within <paramref name="limit"/>. One read per file at a time, on a thread of its
    /// own, since following links can't be cancelled: whoever asks meanwhile gets the same answer. One that hangs keeps one
    /// thread, and once its time is up everybody else hears so at once.
    /// </summary>
    internal static async Task<bool> ReadOnceAsync(string file, Func<Task<bool>> read, TimeSpan limit, CancellationToken cancellationToken)
    {
        var running = Reading.GetOrAdd(file, _ => new(Stopwatch.GetTimestamp(), new(() => Task.Run(async () =>
        {
            try
            {
                return await read();
            }
            finally
            {
                Reading.TryRemove(file, out FileRead? _);
            }
        }))));
        var left = limit - Stopwatch.GetElapsedTime(running.Started);
        try
        {
            return await running.Readable.Value.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken);
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Runs <paramref name="save"/>, a change to how people sign in, and refuses it when no active Admin could sign in after
    /// it while one could before, or when it stops a provider people are sent to (<see cref="SignInDependence"/>). Runs in the caller's write transaction, which a refusal rolls back. It judges what HomePort
    /// itself knows and never asks a provider or the directory: whatever it can't tell counts as a way in, so an outage
    /// doesn't block the save that repairs it.
    /// <para>
    /// While settings about signing in can't be read, often no Admin can sign in already. So a save that repairs some of them also has
    /// to leave an Admin who can (<see cref="RepairNeedsAnAdmin"/>), whoever could before.
    /// </para>
    /// </summary>
    /// <param name="save">Returns null when it saved.</param>
    /// <param name="named">Whether the caller may hear what the providers are called here.</param>
    public static async Task<AdminError?> KeepAnAdminWayInAsync(
        IServiceProvider services, SecretFiles files, Func<Task<AdminError?>> save, CancellationToken cancellationToken, bool named = true)
    {
        var before = await SignInDependence.LoadAsync(services, files, named, cancellationToken);
        // Once by the files as they were read, and once as if every file could be read: one that's only away for a moment
        // mustn't make the last way in look lost already.
        var (could, couldWithFiles) = (await AnyAdminCanAsync(services, files, cancellationToken), await AnyAdminCanAsync(services, SecretFiles.UnknownCount, cancellationToken));
        var unreadable = await UnreadableAsync(services, cancellationToken);
        return await save() is { } refused ? refused
            : (could && !await AnyAdminCanAsync(services, files, cancellationToken)) || (couldWithFiles && !await AnyAdminCanAsync(services, SecretFiles.UnknownCount, cancellationToken)) ? new(StatusCodes.Status409Conflict, NoAdminLeft, Code: NoAdminLeftCode)
            : unreadable.Count > 0 && await RepairedWithoutAnAdminAsync(services, unreadable, files, cancellationToken) ? RepairNeedsAnAdmin
            : SignInDependence.Problem(before, await SignInDependence.LoadAsync(services, files, named, cancellationToken));
    }

    public static AdminError RepairNeedsAnAdmin { get; } = new(StatusCodes.Status409Conflict,
        "Not saved: HomePort couldn't read these settings, and no Admin could sign in after this. Check them and switch on what your Admins sign in with. " +
        "A provider that couldn't be read may ask everybody for a second step again, so choose there who needs one. When the directory and single sign-on both can't be read, " +
        "start with the one your Admins use. Or first set up the Local account under Admin > Single sign-on > Local account: it gets in whatever you choose here.", Code: NoAdminLeftCode);

    // The sections that decide whether somebody can sign in, and can't be read now.
    private static async Task<HashSet<string>> UnreadableAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        HashSet<string> sections = [.. OidcPresets.All.Where(p => config.GetProvider(p.Id).Damaged).Select(p => OidcProviderSettings.SectionFor(p.Id))];
        if (config.Global.Damaged)
        {
            sections.Add(OidcSettings.Section);
        }

        if ((await store.GetAsync<LdapSettings>(LdapSettings.Section, cancellationToken)).Damaged)
        {
            sections.Add(LdapSettings.Section);
        }

        return sections;
    }

    /// <summary>
    /// Whether the save repaired one of <paramref name="before"/>, and no Admin can sign in now. Single sign-on and a provider are two
    /// pages: while one of them still can't be read, the other may be saved if an Admin comes in once both are right. The
    /// second save is judged again.
    /// </summary>
    private static async Task<bool> RepairedWithoutAnAdminAsync(IServiceProvider services, HashSet<string> before, SecretFiles files, CancellationToken cancellationToken)
    {
        var left = await UnreadableAsync(services, cancellationToken);
        if (before.IsSubsetOf(left) || await AnyAdminCanAsync(services, files, cancellationToken))
        {
            return false;
        }

        // The directory needs no other page, so there's nothing to wait for.
        if (!before.Except(left).Any(section => section != LdapSettings.Section))
        {
            return true;
        }

        var db = services.GetRequiredService<HomePortDb>();
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var globalLeft = left.Contains(OidcSettings.Section);
        // Who comes from SHIP needs no link for it.
        var providers = await ShipMode.IsOnAsync(db, cancellationToken)
            ? [.. OidcPresets.All.Select(p => p.Id)]
            : await db.ExternalLogins.Where(l => l.User!.GroupId == GroupLevels.Admin && !l.User.Locked && !l.User.Disabled).Select(l => l.Provider).Distinct().ToListAsync(cancellationToken);
        return !(globalLeft || config.Global.Enabled) || !providers.Any(id =>
            left.Contains(OidcProviderSettings.SectionFor(id)) || (globalLeft && config.GetProvider(id) is { Enabled: true, ClientId.Length: > 0 }));
    }

    public const string NoAdminLeftCode = "signin.no-admin-left";

    public const string NoAdminLeft =
        "Not saved: no Admin could sign in any more. First set up the Local account under Admin > Single sign-on > Local account, or give an Admin another way to sign in that stays on.";

    /// <summary>Whether an active Admin could sign in with the settings as they are in this transaction.</summary>
    internal static async Task<bool> AnyAdminCanAsync(IServiceProvider services, SecretFiles files, CancellationToken cancellationToken)
    {
        var admins = await services.GetRequiredService<HomePortDb>().Users.AsNoTracking()
            .Where(u => u.GroupId == GroupLevels.Admin && !u.Locked && !u.Disabled)
            .OrderByDescending(u => u.IsLocalAccount).ThenBy(u => u.Id)
            .ToListAsync(cancellationToken);
        foreach (var admin in admins)
        {
            if (await HasAnyAsync(services, admin, [], files, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task LoadDiscoveryAsync(OidcHttp oidc, OidcConfig config, CancellationToken cancellationToken)
    {
        await Task.WhenAll(config.UsableProviders()
            .Where(p => !string.IsNullOrWhiteSpace(p.Settings.ClientId))
            .Select(p => p.Preset.DiscoveryUrlFor(p.Settings))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(async url =>
            {
                try
                {
                    await oidc.GetDiscoveryAsync(url, fresh: false, cancellationToken);
                }
                catch (Exception exception) when (exception is OidcConfigurationException or HttpRequestException or System.Text.Json.JsonException or NotSupportedException ||
                                                  (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    // Sign-in couldn't use this provider either; its links don't count.
                }
            }));
    }

    /// <summary>
    /// Whether sign-in would accept <paramref name="link"/> now: its provider is switched on, has the client id and
    /// discovery URL the flow needs (<see cref="OidcFlow.StartAsync"/>) and the credential the token exchange sends (for
    /// Entra with a certificate, a certificate HomePort can read; set to public-client mode, nothing; otherwise, a
    /// confidential client or one whose mode no Admin chose yet, its client secret, stored or in its file, readable),
    /// and the discovery document sign-in has cached (what it checks the
    /// tokens' issuer against, and so what links are matched on) is complete and names the link's issuer. Without a
    /// cached document the issuer isn't known, so the link doesn't count (unless <see cref="SecretFiles.UnknownCounts"/>).
    /// </summary>
    private static async Task<bool> SsoLinkWorksAsync(
        OidcConfig oidc, IMemoryCache? cache, EntraCertificate? certificates, SecretStore secrets, SecretFiles files, ExternalLogin link, CancellationToken cancellationToken)
    {
        if (!oidc.IsUsable(link.Provider) || OidcPresets.Find(link.Provider) is not { } preset)
        {
            return false;
        }

        var provider = oidc.GetProvider(preset.Id);
        var configured = !string.IsNullOrWhiteSpace(provider.ClientId) &&
                         preset.DiscoveryUrlFor(provider) is { } discoveryUrl &&
                         cache is not null &&
                         (OidcHttp.CachedDiscovery(cache, discoveryUrl) is { } discovery
                             ? discovery.MissingField() is null && discovery.Issuer == link.Issuer
                             : files.UnknownCounts);
        // A provider whose mode no Admin chose yet only counts with a secret too.
        return configured && await ProvesItselfAsync(preset, provider, certificates, secrets, files, cancellationToken);
    }

    /// <summary>Whether HomePort has what it proves itself with to <paramref name="provider"/> as its settings are now.</summary>
    public static async Task<bool> ProvesItselfAsync(
        OidcPreset preset, OidcProviderSettings provider, EntraCertificate? certificates, SecretStore secrets, SecretFiles files, CancellationToken cancellationToken)
    {
        if (preset.IsEntra && provider.UsesCertificate)
        {
            return certificates?.Current is not null;
        }

        // A public client proves itself with PKCE alone. Anything else is a confidential client, which the provider only
        // lets in with its secret: the file named in the settings, else the stored one, readable now. A provider whose
        // mode no Admin chose yet (an imported one) only counts with a readable secret too: sign-in would send none
        // without one, and whether the provider then lets it in depends on how the client is registered there, which
        // HomePort can't see. Only an explicit public client counts without a secret.
        if (provider.IsPublicClient)
        {
            return true;
        }

        var secretName = OidcProviderSettings.SecretName(preset.Id);
        var fileReference = SecretFileReference(provider);

        // The file as read before the transaction, and only while the settings still name that same file.
        return fileReference is { } reference
            ? files.IsReadable(preset.Id, reference)
            : await secrets.GetAsync(secretName, cancellationToken) is { Length: > 0 };
    }

    /// <summary>The <c>file:</c> reference sign-in reads the client secret from (<see cref="SecretStore.ResolveAsync"/>), or null.</summary>
    private static string? SecretFileReference(OidcProviderSettings provider) =>
        provider.ClientSecretFile?.Trim() is { Length: > 0 } reference && reference.StartsWith(SecretStore.FileReferencePrefix, StringComparison.Ordinal)
            ? reference
            : null;
}

/// <summary>
/// Whether each provider's client secret file could be read when <see cref="SignInMethods.PrepareAsync"/> looked, keyed by
/// provider id and the reference it read. <see cref="None"/> counts no file-backed secret.
/// </summary>
/// <param name="unknownCounts">See <see cref="UnknownCounts"/>.</param>
internal sealed class SecretFiles(IEnumerable<SecretFiles.Read> reads, bool unknownCounts = false)
{
    private readonly Dictionary<(string, string), bool> _readable = reads.DistinctBy(read => (read.ProviderId, read.Reference)).ToDictionary(read => (read.ProviderId, read.Reference), read => read.Readable);

    /// <summary>Nothing was read, and what isn't known counts (<see cref="UnknownCounts"/>).</summary>
    public static SecretFiles UnknownCount { get; } = new([], unknownCounts: true);

    /// <summary>
    /// What HomePort can't tell without asking somebody else counts as working: a file nobody read, a provider whose
    /// discovery document isn't cached, a second step that provider was trusted with but never proved.
    /// </summary>
    public bool UnknownCounts => unknownCounts;

    public static SecretFiles None { get; } = new([]);

    internal sealed record Read(string ProviderId, string Reference, bool Readable);

    public bool IsReadable(string providerId, string reference) =>
        _readable.TryGetValue((providerId, reference), out var readable) ? readable : unknownCounts;
}
