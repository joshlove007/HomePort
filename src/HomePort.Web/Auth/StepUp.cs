using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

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

    /// <summary>Whether saving <paramref name="next"/> over these lets more through.</summary>
    public bool IsWeakenedBy(StepUpSettings next) =>
        (Ask && (!next.Ask || next.Window() > Window())) || (Required && !next.Required) || (!AcceptSso && next.AcceptSso) ||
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
internal sealed record StepUpStatus(bool Required, bool HasCode, IReadOnlyList<StepUpProvider> CanConfirm);

internal static class StepUp
{
    public static Task<StepUpSettings> SettingsAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<SettingsStore>().GetAsync<StepUpSettings>(StepUpSettings.Section, cancellationToken);

    /// <summary>
    /// Whether account <paramref name="userId"/> has a second step at all: a HomePort code, or a linked provider whose own
    /// one counts here. For what goes by the account and not by a session.
    /// </summary>
    public static async Task<bool> HasSecondStepAsync(IServiceProvider services, int userId, CancellationToken cancellationToken) =>
        Totp.IsUsableSecret(await services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(userId), cancellationToken)) ||
        ((await SettingsAsync(services, cancellationToken)).AcceptSso &&
            (await LinkedSinceAsync(services, userId, DateTime.MaxValue, secondStep: true, cancellationToken)).Count > 0);

    public static async Task<StepUpStatus> StatusAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(services, cancellationToken);
        if (caller is not { Id: { } userId, SessionId: { } sessionId })
        {
            return new StepUpStatus(settings.Required, false, []);
        }

        var secret = await services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(userId), cancellationToken);
        return new StepUpStatus(settings.Required, Totp.IsUsableSecret(secret), await SecondStepProvidersAsync(services, userId, sessionId, settings, cancellationToken));
    }

    /// <summary>
    /// The providers whose second step stands in for a HomePort code in this session of <paramref name="userId"/>. One
    /// qualifies while it's enabled, trusts its own two-factor, hasn't had its settings saved since this session began, and
    /// the person had linked it before then (a link made since proves nothing about who holds the session).
    /// </summary>
    public static async Task<IReadOnlyList<StepUpProvider>> SecondStepProvidersAsync(
        IServiceProvider services, int userId, string sessionId, StepUpSettings settings, CancellationToken cancellationToken) =>
        settings.AcceptSso ? await LinkedProvidersAsync(services, userId, sessionId, cancellationToken, secondStep: true) : [];

    /// <summary>
    /// The providers a fresh sign-in at shows who holds this session, a second step or not: as for <see cref="SecondStepProvidersAsync"/>,
    /// linked before the session began and not changed since.
    /// </summary>
    public static async Task<IReadOnlyList<StepUpProvider>> LinkedProvidersAsync(
        IServiceProvider services, int userId, string sessionId, CancellationToken cancellationToken, bool secondStep = false)
    {
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var created = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.UserId == userId && !s.Revoked && !s.ScreenLocked && s.Expires > now && !s.User!.Locked && !s.User.Disabled)
            .Select(s => (DateTime?)s.Created).FirstOrDefaultAsync(cancellationToken);
        return created is { } since ? await LinkedSinceAsync(services, userId, since, secondStep, cancellationToken) : [];
    }

    private static async Task<List<StepUpProvider>> LinkedSinceAsync(
        IServiceProvider services, int userId, DateTime sessionCreated, bool secondStep, CancellationToken cancellationToken)
    {
        var db = services.GetRequiredService<HomePortDb>();
        var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        // While HomePort follows SHIP, only that SHIP counts, and its second step does without being asked for.
        var following = await ShipDirectory.ShipMode.IsOnAsync(db, cancellationToken);
        var address = await ShipDirectory.ShipMode.AddressAsync(db, cancellationToken);
        var linked = await db.ExternalLogins.AsNoTracking()
            .Where(l => l.UserId == userId && l.Linked <= sessionCreated && (!following || l.Issuer == address))
            .Select(l => l.Provider).Distinct().ToListAsync(cancellationToken);
        // A provider changed since the session began doesn't count for it: whoever holds the session could have pointed it
        // at a server of their own.
        var changed = await db.Settings.AsNoTracking().Where(s => s.Updated > sessionCreated).Select(s => s.Name).ToListAsync(cancellationToken);
        var counting = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in linked)
        {
            if (secondStep
                ? await ShipDirectory.ShipMode.SecondStepCountsAsync(db, id, address, config.GetProvider(id), cancellationToken)
                : !following || (address is not null && await ShipDirectory.ShipMode.IsShipAsync(db, id, address, cancellationToken)))
            {
                counting.Add(id);
            }
        }

        return [.. OidcPresets.All
            .Where(p => counting.Contains(p.Id) && config.IsUsable(p.Id) &&
                !changed.Contains(OidcProviderSettings.SectionFor(p.Id)))
            .Select(p => new StepUpProvider(p.Id, p.NameFor(config.GetProvider(p.Id))))];
    }
}
