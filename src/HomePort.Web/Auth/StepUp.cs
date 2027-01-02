using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth;

/// <summary>
/// "Confirm it's you before sensitive changes" (settings section <c>stepup</c>, Admin &gt; Sign-in; docs/sso.md), the suite's
/// standard. The config API can't reach it (no key maps here); only <see cref="StepUpAdmin"/> writes it.
/// </summary>
internal sealed class StepUpSettings : ReadableWhenDamaged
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
            Other = Other,
        };
        foreach (var group in Enum.GetValues<ConfirmGroup>())
        {
            both.Choose(group, (ConfirmChoice)Math.Max((int)Chosen(group), (int)other.Chosen(group)));
        }

        return both;
    }

    public StepUpSettings Copy() => new() { Ask = Ask, Hours = (int)Window().TotalHours, Groups = new(Groups ?? []), Required = Required, AcceptSso = AcceptSso, Other = Other };

    public bool Same(StepUpSettings other) =>
        Ask == other.Ask && Window() == other.Window() && Required == other.Required && AcceptSso == other.AcceptSso &&
        Enum.GetValues<ConfirmGroup>().All(group => Chosen(group) == other.Chosen(group));

    // A word nobody knows would fall back to the group's default, which may ask for less.
    protected override bool IsWhole(JsonElement stored) =>
        Groups.Values.All(IsChoice);

    private static bool IsChoice(string name) => Enum.TryParse<ConfirmChoice>(name, out var choice) && Enum.IsDefined(choice);

    protected override void StayStrict(IReadOnlySet<string> missing)
    {
        if (!Groups.Values.All(IsChoice))
        {
            NotKnown(nameof(Groups));
        }

        Groups = Groups.ToDictionary(group => group.Key, group => IsChoice(group.Value) ? group.Value : nameof(ConfirmChoice.EveryTime));
    }

    protected override void BeStrict() =>
        (Hours, Groups) = (1, Enum.GetValues<ConfirmGroup>().ToDictionary(group => group.ToString(), _ => nameof(ConfirmChoice.EveryTime)));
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

    /// <summary>What the providers answered for this, by address.</summary>
    internal IReadOnlyDictionary<string, OidcDiscovery?>? Taken { get; init; }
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

        var links = await LinkedSinceAsync(services, userId, DateTime.MaxValue, secondStep: true, cancellationToken);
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
        var code = Totp.IsUsableSecret(secret);
        var links = await SecondStepLinksAsync(services, userId, sessionId, cancellationToken, ask: !code);
        return new StepUpStatus(settings.Required, code, links.Counting, links.NotNow);
    }

    /// <summary>
    /// The providers whose second step stands in for a HomePort code in this session of <paramref name="userId"/>:
    /// <see cref="SecondStepRules.Table"/> decides. A link made since the session began proves nothing about who holds it.
    /// </summary>
    public static async Task<IReadOnlyList<StepUpProvider>> SecondStepProvidersAsync(
        IServiceProvider services, int userId, string sessionId, CancellationToken cancellationToken) =>
        (await SecondStepLinksAsync(services, userId, sessionId, cancellationToken)).Counting;

    /// <summary>As <see cref="SecondStepProvidersAsync"/>, with those that can't be used right now: they're a second step all the same.</summary>
    /// <param name="ask">Off for somebody with a HomePort code: that always works, so nobody waits for a provider, and what HomePort knows itself is enough.</param>
    public static async Task<StepUpLinks> SecondStepLinksAsync(
        IServiceProvider services, int userId, string sessionId, CancellationToken cancellationToken, bool ask = true) =>
        await LinkedAsync(services, userId, sessionId, secondStep: true, cancellationToken, ask);

    /// <summary>
    /// The providers a fresh sign-in at shows who holds this session, a second step or not: as for <see cref="SecondStepProvidersAsync"/>,
    /// linked before the session began and not changed since.
    /// </summary>
    /// <param name="taken">What the providers answered for <see cref="SecondStepLinksAsync"/> just before: nobody waits twice, and both go by the same.</param>
    public static async Task<IReadOnlyList<StepUpProvider>> LinkedProvidersAsync(
        IServiceProvider services, int userId, string sessionId, CancellationToken cancellationToken, IReadOnlyDictionary<string, OidcDiscovery?>? taken = null) =>
        (await LinkedAsync(services, userId, sessionId, secondStep: false, cancellationToken, taken: taken)).Counting;

    private static async Task<StepUpLinks> LinkedAsync(IServiceProvider services, int userId, string sessionId, bool secondStep, CancellationToken cancellationToken, bool ask = true,
        IReadOnlyDictionary<string, OidcDiscovery?>? taken = null)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var created = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.UserId == userId && !s.Revoked && !s.ScreenLocked && s.Expires > now && !s.User!.Locked && !s.User.Disabled)
            .Select(s => (DateTime?)s.Created).FirstOrDefaultAsync(cancellationToken);
        return created is { } since ? await LinkedSinceAsync(services, userId, since, secondStep, cancellationToken, ask, askAll: true, taken) : StepUpLinks.None;
    }

    /// <param name="askAll">
    /// Asks those whose second step doesn't count too, in the same wait: when nobody's does, the box looks for them next.
    /// </param>
    private static async Task<StepUpLinks> LinkedSinceAsync(
        IServiceProvider services, int userId, DateTime sessionCreated, bool secondStep, CancellationToken cancellationToken, bool ask = true, bool askAll = false,
        IReadOnlyDictionary<string, OidcDiscovery?>? taken = null)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var store = services.GetRequiredService<SettingsStore>();
        var config = await OidcConfig.LoadAsync(store, cancellationToken);
        // While HomePort follows SHIP, only that SHIP counts, and its second step does without being asked for.
        var following = await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken);
        var address = await ShipDirectory.ShipMode.AddressAsync(db, cancellationToken);
        var linked = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == userId && (!following || address == null || l.Issuer == address))
            .Select(l => new { l.Provider, l.Issuer, l.Linked }).ToListAsync(cancellationToken);
        if (linked.Count == 0)
        {
            return StepUpLinks.None;
        }

        var saved = await db.Settings.AsNoTracking().Select(s => new { s.Name, s.Updated }).ToDictionaryAsync(s => s.Name, s => s.Updated, cancellationToken);
        var accepted = !secondStep || (await SettingsAsync(services, cancellationToken)).AcceptSso;
        bool SavedSinceThen(string section) => saved.GetValueOrDefault(section) > sessionCreated;
        // Whether it's on can't be told then; that it can't decides below.
        var unknown = config.Global.Damaged || config.Global.EnabledUnknown;
        var enabled = config.Global.Enabled || unknown;
        var sso = (enabled, accepted) is (true, true) ? SsoCounts.Yes
            : (enabled || SavedSinceThen(OidcSettings.Section)) && (accepted || SavedSinceThen(StepUpSettings.Section)) ? SsoCounts.SwitchedOffSince
            : SsoCounts.NotAllAlong;
        var found = new List<(OidcPreset Preset, OidcProviderSettings Provider, string Issuer, bool SinceSaved, DateTime Saved, SecondStepFacts Facts)>();
        var readable = !unknown && (!following || address is not null);
        foreach (var preset in OidcPresets.All)
        {
            if (linked.FirstOrDefault(l => l.Provider == preset.Id) is not { } link)
            {
                continue;
            }

            var provider = config.GetProvider(preset.Id);
            var trusted = secondStep
                ? await ShipDirectory.ShipMode.SecondStepCountsAsync(db, preset.Id, address, provider, cancellationToken)
                : !following || (address is not null && await ShipDirectory.ShipMode.IsShipAsync(db, preset.Id, address, cancellationToken));
            // Following SHIP, it's SHIP's exactly already. Otherwise who the provider is only gets asked when that decides.
            var facts = new SecondStepFacts(link.Linked <= sessionCreated, sso, SavedSinceThen(OidcProviderSettings.SectionFor(preset.Id)),
                trusted, provider.Enabled, SaysWho.Theirs, SaysWho.Nothing, Fits: false,
                Readable: readable && IsReadable(provider));
            var savedAt = saved.GetValueOrDefault(OidcProviderSettings.SectionFor(preset.Id));
            found.Add((preset, provider, link.Issuer, link.Linked >= savedAt, savedAt, facts));
        }

        bool WhoDecides(SecondStepFacts facts) => !following && SecondStepRules.Answer(facts) == SecondStep.Has;
        // Everything below goes by these: an answer that comes later counts the next time.
        var documents = taken ?? await DocumentsAsync(services, db,
            [.. found.Where(p => WhoDecides(askAll ? p.Facts with { Trusted = true, Sso = enabled ? SsoCounts.Yes : p.Facts.Sso } : p.Facts)).Select(p => (Url: p.Preset.DiscoveryUrlFor(p.Provider), p.Saved)).Where(p => p.Url is not null).Select(p => (p.Url!, p.Saved)).Distinct()],
            ask, cancellationToken);

        var (counting, notNow) = (new List<StepUpProvider>(), new List<StepUpNotNow>());
        foreach (var (preset, provider, issuer, sinceSaved, _, known) in found)
        {
            var facts = WhoDecides(known) ? await WithWhoAsync(services, db, preset, provider, documents, issuer, sinceSaved, known, cancellationToken) : known;
            switch (SecondStepRules.Answer(facts))
            {
                case SecondStep.Has:
                    counting.Add(new StepUpProvider(preset.Id, preset.NameFor(provider)));
                    break;
                case SecondStep.NotNow:
                    notNow.Add(new StepUpNotNow(preset.Id, preset.NameFor(provider), Changed: facts.Saved || sso != SsoCounts.Yes,
                        Setting: !facts.Saved && !accepted));
                    break;
            }
        }

        return new StepUpLinks(counting, notNow) { Taken = documents };
    }

    /// <summary>
    /// Whether this account's second step can't be told because of settings that can't be read. Waiting doesn't help then.
    /// </summary>
    public static async Task<bool> IsUnreadableAsync(IServiceProvider services, int userId, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var linked = await db.ExternalLogins.AsNoTracking().Where(l => l.UserId == userId).Select(l => l.Provider).ToListAsync(cancellationToken);
        return linked.Count > 0 && (config.Global.Damaged || config.Global.EnabledUnknown || linked.Any(id => !IsReadable(config.GetProvider(id))) ||
            (await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken) && await ShipDirectory.ShipMode.IsUnreadableAsync(db, cancellationToken)));
    }

    private static bool IsReadable(OidcProviderSettings provider) => !provider.Damaged && !provider.EnabledUnknown;

    /// <summary>For all the providers together: one that answers does so well within this, and nobody is kept waiting for those that don't.</summary>
    internal static readonly TimeSpan AskLimit = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long one that didn't answer isn't asked again here. A save of the provider ends it, and so does a sign-in there: that
    /// reads the document, which is looked at first.
    /// </summary>
    private static readonly TimeSpan NoAnswerFor = TimeSpan.FromMinutes(2);

    /// <summary>
    /// What each of these providers says it is, null for one that hasn't said. With <paramref name="ask"/> those sign-in's cache
    /// has nothing of are asked, all at the same time. One that answers too late can't be used now, but its answer still gets there.
    /// </summary>
    private static async Task<Dictionary<string, OidcDiscovery?>> DocumentsAsync(
        IServiceProvider services, HomePortDb db, IReadOnlyList<(string Url, DateTime Saved)> providers, bool ask, CancellationToken cancellationToken)
    {
        if (services.GetService<IMemoryCache>() is not { } cache)
        {
            return [];
        }

        var documents = Now();
        // Nobody waits for a provider inside a write transaction. Pages and the API look before theirs, which fills the cache.
        if (!ask || db.Database.CurrentTransaction is not null || services.GetService<OidcHttp>() is not { } oidc)
        {
            return documents;
        }

        var silent = providers.Where(p => documents[p.Url] is null && !cache.TryGetValue(NoAnswer(p), out _)).ToList();
        if (silent.Count == 0)
        {
            return documents;
        }

        try
        {
            // Fresh: a failure that sign-in remembers may be from before a save.
            await Task.WhenAll(silent.Select(p => oidc.GetDiscoveryAsync(p.Url, fresh: true, CancellationToken.None))).WaitAsync(AskLimit, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // One doesn't answer now, or with something else.
        }

        documents = Now();
        foreach (var provider in silent.Where(p => documents[p.Url] is null))
        {
            cache.Set(NoAnswer(provider), true, NoAnswerFor);
        }

        return documents;

        Dictionary<string, OidcDiscovery?> Now() => providers.Select(p => p.Url).Distinct().ToDictionary(url => url, url => WholeDocument(cache, url));

        static (string, string, DateTime) NoAnswer((string Url, DateTime Saved) provider) => ("step-up-no-answer", provider.Url, provider.Saved);
    }

    private static OidcDiscovery? WholeDocument(IMemoryCache cache, string url) =>
        OidcHttp.CachedDiscovery(cache, url) is { } document && document.MissingField() is null ? document : null;

    /// <summary>
    /// Adds who <paramref name="provider"/> is now, next to <paramref name="issuer"/>, a link's. Sign-in takes no other, so a
    /// link from an address it had before is no way to confirm anything.
    /// </summary>
    private static async Task<SecondStepFacts> WithWhoAsync(
        IServiceProvider services, HomePortDb db, OidcPreset preset, OidcProviderSettings provider, IReadOnlyDictionary<string, OidcDiscovery?> documents, string issuer, bool linkedSinceSaved,
        SecondStepFacts facts, CancellationToken cancellationToken)
    {
        // Nobody's until it's shown: whatever goes wrong here ends in "can't tell".
        facts = facts with { Document = SaysWho.Nothing };
        if (preset.DiscoveryUrlFor(provider) is not { } url)
        {
            return facts;
        }

        // Only a whole document says anything: that it's the link's, or, when it's the one for this address, that it's another's.
        if (documents.GetValueOrDefault(url) is { Issuer: { } named } && (named == issuer || IsFor(url, named, preset)))
        {
            await KnownIssuers.RememberAsync(services, db, preset, provider, named, cancellationToken);
            return facts with { Document = Who(named) };
        }

        // An outage takes nobody's second step: what HomePort knows itself decides. The address is the issuer's own by the
        // standard (OpenID Connect Discovery §4). Entra set up by a domain names its tenant's id instead, so that's remembered.
        return facts with
        {
            Remembered = await KnownIssuers.FindAsync(services, preset, provider, cancellationToken) is { } before ? Who(before) : SaysWho.Nothing,
            Fits = linkedSinceSaved || IsStandardAddress(url, issuer),
        };

        SaysWho Who(string said) => said == issuer ? SaysWho.Theirs : SaysWho.Another;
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
