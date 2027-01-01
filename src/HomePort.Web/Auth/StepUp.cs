using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth;

/// <summary>
/// "Confirm it's you before sensitive changes" (settings section <c>stepup</c>, Admin &gt; Sign-in; docs/sso.md), the suite's
/// standard. The config API can't reach it (no key maps here); only <see cref="StepUpAdmin"/> writes it.
/// </summary>
internal sealed class StepUpSettings
{
    public const string Section = "stepup";

    public const int DefaultHours = 8;

    public const int MaxHours = 24;

    /// <summary>Off: nothing asks after the sign-in, whatever the groups say.</summary>
    public bool Ask { get; set; } = true;

    /// <summary>How long one confirmation lasts in its session, 1 to <see cref="MaxHours"/>.</summary>
    public int Hours { get; set; } = DefaultHours;

    /// <summary>The choices that aren't the group's default, by the names of <see cref="ConfirmGroup"/> and <see cref="ConfirmChoice"/>.</summary>
    public Dictionary<string, string> Groups { get; set; } = [];

    /// <summary>What can do most (<see cref="ConfirmNeed.SecondStep"/>) takes a second step; a password alone doesn't do.</summary>
    public bool Required { get; set; } = true;

    /// <summary>A second step proved by the single sign-on provider counts instead of a HomePort code.</summary>
    public bool AcceptSso { get; set; } = true;

    /// <summary>What was chosen for <paramref name="group"/>, also while <see cref="Ask"/> is off.</summary>
    public ConfirmChoice Chosen(ConfirmGroup group) =>
        Groups?.GetValueOrDefault(group.ToString()) is { } name && Enum.TryParse<ConfirmChoice>(name, out var choice) && Enum.IsDefined(choice)
            ? choice
            : ConfirmedChanges.DefaultFor(group);

    public void Choose(ConfirmGroup group, ConfirmChoice choice)
    {
        if (choice == ConfirmedChanges.DefaultFor(group))
        {
            Groups.Remove(group.ToString());
        }
        else
        {
            Groups[group.ToString()] = choice.ToString();
        }
    }

    /// <summary>What applies to <paramref name="group"/> now.</summary>
    public ConfirmChoice ChoiceFor(ConfirmGroup group) => Ask ? Chosen(group) : ConfirmChoice.Never;

    /// <summary>The group that asks most among <paramref name="groups"/>, for a change that belongs to several.</summary>
    public ConfirmGroup Strictest(IEnumerable<ConfirmGroup> groups) => groups.MaxBy(ChoiceFor);

    public TimeSpan Window() => TimeSpan.FromHours(Math.Clamp(Hours, 1, MaxHours));

    /// <summary>
    /// Whether saving <paramref name="next"/> over these asks for less, now or once it's switched on, or can take somebody's second step
    /// away: single sign-on's either way, since without it a password can be all that's left.
    /// </summary>
    public bool IsWeakenedBy(StepUpSettings next) =>
        (Ask && !next.Ask) || (Ask == next.Ask && next.Window() > Window()) || (Required && !next.Required) || AcceptSso != next.AcceptSso ||
        Enum.GetValues<ConfirmGroup>().Any(group => next.Chosen(group) < Chosen(group));

    /// <summary>The stronger of each choice, for a restore: it never loosens what this install asks.</summary>
    public StepUpSettings StrongerOf(StepUpSettings other)
    {
        var both = new StepUpSettings
        {
            Ask = Ask || other.Ask,
            Hours = (int)(Ask == other.Ask ? TimeSpan.FromHours(Math.Min(Window().TotalHours, other.Window().TotalHours)) : (Ask ? this : other).Window()).TotalHours,
            Required = Required || other.Required,
            AcceptSso = AcceptSso && other.AcceptSso,
        };
        foreach (var group in Enum.GetValues<ConfirmGroup>())
        {
            both.Choose(group, (ConfirmChoice)Math.Max((int)Chosen(group), (int)other.Chosen(group)));
        }

        return both;
    }

    public StepUpSettings Copy() => new() { Ask = Ask, Hours = (int)Window().TotalHours, Groups = new(Groups ?? []), Required = Required, AcceptSso = AcceptSso };

    public bool Same(StepUpSettings other) =>
        Ask == other.Ask && Window() == other.Window() && Required == other.Required && AcceptSso == other.AcceptSso &&
        Enum.GetValues<ConfirmGroup>().All(group => Chosen(group) == other.Chosen(group));
}

internal sealed record StepUpProvider(string Id, string Name);

/// <summary>What the signed-in person can confirm the strongest changes with; only for showing it, <see cref="SignInProof"/> decides.</summary>
/// <param name="CanConfirm">The providers whose second step counts for them.</param>
/// <param name="NotNow">Those whose second step is theirs too, and can't be used right now.</param>
internal sealed record StepUpStatus(bool Required, bool HasCode, IReadOnlyList<StepUpProvider> CanConfirm, IReadOnlyList<StepUpNotNow> NotNow);

/// <summary>A linked provider that can't be used right now.</summary>
/// <param name="Changed">Its settings were saved after this session began, or it was switched off, so a new one is needed. Otherwise HomePort can't reach it, and can't tell whether the link is to it.</param>
/// <param name="Setting">What changed is whether single sign-on's second step counts at all (<see cref="StepUpSettings.AcceptSso"/>).</param>
internal sealed record StepUpNotNow(string Id, string Name, bool Changed, bool Setting = false);

/// <param name="Counting">What can be used.</param>
internal sealed record StepUpLinks(IReadOnlyList<StepUpProvider> Counting, IReadOnlyList<StepUpNotNow> NotNow)
{
    public static StepUpLinks None { get; } = new([], []);
}

/// <summary>Whether somebody has a second step. Only <see cref="None"/> is like never having had one.</summary>
internal enum SecondStep
{
    None,

    /// <summary>They have one, or HomePort can't tell right now.</summary>
    NotNow,
    Has,
}

internal static class StepUp
{
    public static Task<StepUpSettings> SettingsAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<SettingsStore>().GetAsync<StepUpSettings>(StepUpSettings.Section, cancellationToken);

    /// <summary>
    /// Whether account <paramref name="userId"/> has a second step at all: a HomePort code, or a linked provider whose own
    /// one counts here. For what goes by the account and not by a session.
    /// </summary>
    public static async Task<SecondStep> SecondStepAsync(IServiceProvider services, int userId, CancellationToken cancellationToken)
    {
        if (Totp.IsUsableSecret(await services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(userId), cancellationToken)))
        {
            return SecondStep.Has;
        }

        var links = (await SettingsAsync(services, cancellationToken)).AcceptSso
            ? await LinkedSinceAsync(services, userId, DateTime.MaxValue, secondStep: true, cancellationToken)
            : StepUpLinks.None;
        return links.Counting.Count > 0 ? SecondStep.Has : links.NotNow.Count > 0 ? SecondStep.NotNow : SecondStep.None;
    }

    public static async Task<StepUpStatus> StatusAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(services, cancellationToken);
        if (caller is not { Id: { } userId, SessionId: { } sessionId })
        {
            return new StepUpStatus(settings.Required, false, [], []);
        }

        var secret = await services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(userId), cancellationToken);
        var links = await SecondStepLinksAsync(services, userId, sessionId, settings, cancellationToken);
        return new StepUpStatus(settings.Required, Totp.IsUsableSecret(secret), links.Counting, links.NotNow);
    }

    /// <summary>
    /// The providers whose second step stands in for a HomePort code in this session of <paramref name="userId"/>. One
    /// qualifies while it's enabled, trusts its own two-factor, hasn't had its settings saved since this session began, and
    /// the person had linked it before then (a link made since proves nothing about who holds the session), as the provider is now
    /// (<see cref="IsIssuerNowAsync"/>).
    /// </summary>
    public static async Task<IReadOnlyList<StepUpProvider>> SecondStepProvidersAsync(
        IServiceProvider services, int userId, string sessionId, StepUpSettings settings, CancellationToken cancellationToken) =>
        (await SecondStepLinksAsync(services, userId, sessionId, settings, cancellationToken)).Counting;

    /// <summary>As <see cref="SecondStepProvidersAsync"/>, with those that can't be used right now: they're a second step all the same.</summary>
    public static async Task<StepUpLinks> SecondStepLinksAsync(
        IServiceProvider services, int userId, string sessionId, StepUpSettings settings, CancellationToken cancellationToken) =>
        settings.AcceptSso ? await LinkedAsync(services, userId, sessionId, secondStep: true, cancellationToken)
        : await SettingsSavedSinceAsync(services, sessionId, cancellationToken) && await LinkedAsync(services, userId, sessionId, secondStep: true, cancellationToken) is var links
            // Switched off since this session began: in it, that isn't as if they never had one.
            ? new StepUpLinks([], [.. links.Counting.Select(p => new StepUpNotNow(p.Id, p.Name, Changed: true, Setting: true)), .. links.NotNow])
            : StepUpLinks.None;

    private static async Task<bool> SettingsSavedSinceAsync(IServiceProvider services, string sessionId, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        return await db.Sessions.AsNoTracking().AnyAsync(s => s.Id == sessionId && db.Settings.Any(x => x.Name == StepUpSettings.Section && x.Updated > s.Created), cancellationToken);
    }

    /// <summary>
    /// The providers a fresh sign-in at shows who holds this session, a second step or not: as for <see cref="SecondStepProvidersAsync"/>,
    /// linked before the session began and not changed since.
    /// </summary>
    public static async Task<IReadOnlyList<StepUpProvider>> LinkedProvidersAsync(
        IServiceProvider services, int userId, string sessionId, CancellationToken cancellationToken) =>
        (await LinkedAsync(services, userId, sessionId, secondStep: false, cancellationToken)).Counting;

    private static async Task<StepUpLinks> LinkedAsync(IServiceProvider services, int userId, string sessionId, bool secondStep, CancellationToken cancellationToken)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var created = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.UserId == userId && !s.Revoked && !s.ScreenLocked && s.Expires > now && !s.User!.Locked && !s.User.Disabled)
            .Select(s => (DateTime?)s.Created).FirstOrDefaultAsync(cancellationToken);
        return created is { } since ? await LinkedSinceAsync(services, userId, since, secondStep, cancellationToken) : StepUpLinks.None;
    }

    private static async Task<StepUpLinks> LinkedSinceAsync(
        IServiceProvider services, int userId, DateTime sessionCreated, bool secondStep, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        // While HomePort follows SHIP, only that SHIP counts, and its second step does without being asked for.
        var following = await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken);
        var address = await ShipDirectory.ShipMode.AddressAsync(db, cancellationToken);
        var linked = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == userId && l.Linked <= sessionCreated && (!following || l.Issuer == address))
            .Select(l => new { l.Provider, l.Issuer, l.Linked }).ToListAsync(cancellationToken);
        // A provider changed since the session began doesn't count for it: whoever holds the session could have pointed it
        // at a server of their own.
        var saved = await db.Settings.AsNoTracking().Select(s => new { s.Name, s.Updated }).ToDictionaryAsync(s => s.Name, s => s.Updated, cancellationToken);
        var (counting, notNow) = (new List<StepUpProvider>(), new List<StepUpNotNow>());
        foreach (var preset in OidcPresets.All)
        {
            var changed = saved.GetValueOrDefault(OidcProviderSettings.SectionFor(preset.Id));
            var provider = config.GetProvider(preset.Id);
            if (linked.FirstOrDefault(l => l.Provider == preset.Id) is not { } link)
            {
                continue;
            }

            // Whatever was saved, also when that switched it off or stopped trusting its second step: in this session it isn't
            // as if they never had one.
            if (changed > sessionCreated || (!config.Global.Enabled && saved.GetValueOrDefault(OidcSettings.Section) > sessionCreated))
            {
                notNow.Add(new StepUpNotNow(preset.Id, preset.NameFor(provider), Changed: true));
                continue;
            }

            if (!config.IsUsable(preset.Id) ||
                !(secondStep
                    ? await ShipDirectory.ShipMode.SecondStepCountsAsync(db, preset.Id, address, provider, cancellationToken)
                    : !following || (address is not null && await ShipDirectory.ShipMode.IsShipAsync(db, preset.Id, address, cancellationToken))))
            {
                continue;
            }

            // Following SHIP, it's SHIP's exactly already.
            if (following || await IsIssuerNowAsync(services, db, preset, provider, link.Issuer, link.Linked >= changed, cancellationToken) is var its && its == true)
            {
                counting.Add(new StepUpProvider(preset.Id, preset.NameFor(provider)));
            }
            else if (its is null)
            {
                notNow.Add(new StepUpNotNow(preset.Id, preset.NameFor(provider), Changed: false));
            }
        }

        return new StepUpLinks(counting, notNow);
    }

    /// <summary>A provider that answers does so well within this; the page isn't kept waiting for one that doesn't.</summary>
    private static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether <paramref name="issuer"/>, a link's, is who <paramref name="provider"/> is now. Sign-in takes no other, so a link
    /// from an address it had before is no way to confirm anything: its account is like one without. Null when HomePort can't
    /// tell right now, which is never the same as no.
    /// </summary>
    /// <param name="linkedSince">The link was made with the settings as they are now.</param>
    private static async Task<bool?> IsIssuerNowAsync(
        IServiceProvider services, HomePortDb db, OidcPreset preset, OidcProviderSettings provider, string issuer, bool linkedSince, CancellationToken cancellationToken)
    {
        // Nobody's until it's shown: whatever goes wrong here ends in "can't tell".
        if (preset.DiscoveryUrlFor(provider) is not { } url)
        {
            return null;
        }

        var document = services.GetService<IMemoryCache>() is { } cache ? OidcHttp.CachedDiscovery(cache, url) : null;
        // Nobody waits for a provider inside a write transaction. Pages and the API look before theirs, which fills the cache.
        if ((document is null || document.MissingField() is not null) && db.Database.CurrentTransaction is null && services.GetService<OidcHttp>() is { } oidc)
        {
            try
            {
                document = await oidc.GetDiscoveryAsync(url, fresh: false, CancellationToken.None).WaitAsync(AskLimit, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // It doesn't answer now, or with something else.
            }
        }

        // Only a whole document says anything: that it's the link's, or, when it's the one for this address, that it's another's.
        if (document is { Issuer: { } named } && document.MissingField() is null && (named == issuer || IsFor(url, named, preset)))
        {
            await KnownIssuers.RememberAsync(services, db, preset, provider, named, cancellationToken);
            return named == issuer;
        }

        // An outage takes nobody's second step: what HomePort knows itself decides. The address is the issuer's own by the
        // standard (OpenID Connect Discovery §4). Entra set up by a domain names its tenant's id instead, so that's remembered.
        return linkedSince || IsStandardAddress(url, issuer) ? true
            : await KnownIssuers.FindAsync(services, preset, provider, cancellationToken) is { } before ? before == issuer
            : null;
    }

    // Whether the document at this address is the one of that issuer, and not one some other address answered with.
    private static bool IsFor(string url, string issuer, OidcPreset preset) =>
        OidcHttp.IsSecureUrl(issuer) &&
        (IsStandardAddress(url, issuer) ||
         (preset.IsEntra && new Uri(issuer) is var tenant && new Uri(url).Authority == tenant.Authority &&
          tenant.AbsolutePath.Trim('/').Split('/') is [var id, "v2.0"] && Guid.TryParseExact(id, "D", out _)));

    private static bool IsStandardAddress(string url, string issuer)
    {
        return Address(url) is { } address && address == Address(issuer.TrimEnd('/') + "/.well-known/openid-configuration");

        static string? Address(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : null;
    }
}
