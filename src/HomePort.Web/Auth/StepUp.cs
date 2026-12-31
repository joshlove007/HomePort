using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// How sensitive actions are confirmed (settings section <c>stepup</c>, Admin &gt; Sign-in; docs/sso.md). The config API
/// can't reach it (no key maps here); only <see cref="StepUpAdmin"/> writes it.
/// </summary>
internal sealed class StepUpSettings
{
    public const string Section = "stepup";

    public const int WholeSession = 0;

    public const int DefaultMinutes = 60;

    public static readonly IReadOnlyList<int> Windows = [15, DefaultMinutes, 720, WholeSession];

    public bool Required { get; set; } = true;

    /// <summary>A second step proved by the single sign-on provider counts instead of a HomePort code.</summary>
    public bool AcceptSso { get; set; } = true;

    /// <summary>How long it counts after the person signed in there; <see cref="WholeSession"/> for as long as the session.</summary>
    public int SsoMinutes { get; set; } = DefaultMinutes;

    /// <summary><see cref="SsoMinutes"/> as a time; null for the whole session.</summary>
    public TimeSpan? Window() =>
        SsoMinutes == WholeSession ? null : TimeSpan.FromMinutes(Windows.Contains(SsoMinutes) ? SsoMinutes : DefaultMinutes);

    /// <summary>Whether saving <paramref name="next"/> over these lets more through.</summary>
    public bool IsWeakenedBy(StepUpSettings next) =>
        (Required && !next.Required) || (!AcceptSso && next.AcceptSso) || (next.Window() ?? TimeSpan.MaxValue) > (Window() ?? TimeSpan.MaxValue);
}

internal sealed record StepUpProvider(string Id, string Name);

/// <summary>What the signed-in person can confirm with right now; only for showing it, <see cref="FreshCode"/> decides.</summary>
/// <param name="Counting">The provider whose sign-in counts now.</param>
/// <param name="CanConfirm">The providers the person could confirm with again.</param>
internal sealed record StepUpStatus(bool Required, string? Counting, bool HasCode, IReadOnlyList<StepUpProvider> CanConfirm);

internal static class StepUp
{
    public static Task<StepUpSettings> SettingsAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<SettingsStore>().GetAsync<StepUpSettings>(StepUpSettings.Section, cancellationToken);

    public static async Task<StepUpStatus> StatusAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(services, cancellationToken);
        if (caller.Id is not { } userId)
        {
            return new StepUpStatus(settings.Required, null, false, []);
        }

        var (counting, canConfirm) = await SsoAsync(services, userId, caller.SessionId, settings, cancellationToken);
        var secret = await services.GetRequiredService<SecretStore>().GetAsync(PasswordSignIn.TotpSecretName(userId), cancellationToken);
        return new StepUpStatus(settings.Required, counting?.Name, Totp.IsUsableSecret(secret), canConfirm);
    }

    /// <summary>
    /// The provider an Admin or Co-Admin has to confirm with before this session sets up a HomePort two-factor code, or
    /// null when it may. A new code confirms sensitive actions, so when the person could already confirm with single
    /// sign-on that has to count first: otherwise whoever holds the session gets a code of their own. Someone with nothing
    /// to confirm with may set one up (it raises a security alert); anyone else needs nothing.
    /// </summary>
    public static async Task<StepUpProvider?> ConfirmBeforeCodeAsync(IServiceProvider services, int userId, int groupId, string? sessionId, CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(services, cancellationToken);
        if (!GroupLevels.Allows(groupId, GroupLevels.CoAdmin) || !settings.Required)
        {
            return null;
        }

        var (counting, canConfirm) = await SsoAsync(services, userId, sessionId, settings, cancellationToken);
        return counting is not null || canConfirm.Count == 0 ? null : canConfirm[0];
    }

    /// <summary>
    /// Single sign-on as a second factor for this session of <paramref name="userId"/>. A provider qualifies while it's
    /// enabled, trusts its own two-factor, hasn't had its settings saved since this session began, and the person had linked
    /// it before then (a link made since proves nothing about who holds the session). Its sign-in counts when this session's
    /// second step was done there (at sign-in, or confirmed again since) within the window.
    /// </summary>
    public static async Task<(StepUpProvider? Counting, IReadOnlyList<StepUpProvider> CanConfirm)> SsoAsync(
        IServiceProvider services, int userId, string? sessionId, StepUpSettings settings, CancellationToken cancellationToken)
    {
        if (!settings.AcceptSso || sessionId is null)
        {
            return (null, []);
        }

        var db = services.GetRequiredService<HomePortDb>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var session = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.UserId == userId && !s.Revoked && !s.ScreenLocked && s.Expires > now && !s.User!.Locked && !s.User.Disabled)
            .Select(s => new { s.Method, s.SecondFactor, s.Created, s.AuthTime, s.ConfirmedProvider, s.ConfirmedAt })
            .FirstOrDefaultAsync(cancellationToken);
        if (session is null)
        {
            return (null, []);
        }

        var providers = await LinkedSinceAsync(services, userId, session.Created, secondStep: true, cancellationToken);

        var window = settings.Window();
        bool Fresh(DateTime at) => window is null || now - at <= window;
        var signedInWith = session.SecondFactor == OidcAssurance.ByProvider && Fresh(session.AuthTime ?? session.Created)
            ? OidcSessionInfo.ProviderOf(session.Method)
            : null;
        var confirmedWith = session.ConfirmedAt is { } confirmed && Fresh(confirmed) ? session.ConfirmedProvider : null;
        return (providers.Find(p => p.Id == confirmedWith) ?? providers.Find(p => p.Id == signedInWith), providers);
    }

    /// <summary>
    /// The providers a fresh sign-in at shows who holds this session, a second step or not: as for <see cref="SsoAsync"/>,
    /// linked before the session began and not changed since.
    /// </summary>
    public static async Task<IReadOnlyList<StepUpProvider>> LinkedProvidersAsync(IServiceProvider services, int userId, string sessionId, CancellationToken cancellationToken)
    {
        var created = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.UserId == userId && !s.Revoked).Select(s => (DateTime?)s.Created).FirstOrDefaultAsync(cancellationToken);
        return created is { } since ? await LinkedSinceAsync(services, userId, since, secondStep: false, cancellationToken) : [];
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
