using HomePort.Data;
using HomePort.Web.Admin;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What was wrong with a provider's sign-in time. Saved by number.</summary>
internal enum OidcTimeFault
{
    /// <summary>There was none.</summary>
    Missing = 0,

    /// <summary>It was in the future.</summary>
    ClockAhead = 1,

    /// <summary>It was too old only because the provider's clock is behind.</summary>
    ClockBehind = 2,
}

/// <summary>What HomePort made of a provider's answer.</summary>
internal enum OidcAnswer
{
    /// <summary>An ordinary sign-in.</summary>
    SignIn,

    /// <summary>A confirmation that didn't count because of its sign-in time.</summary>
    Refused,

    /// <summary>A confirmation that counted.</summary>
    Confirmed,
}

/// <param name="Setup">The address and client it was set up with then. Another setup's answers say nothing about this one.</param>
internal sealed record OidcSignInTimeProblem(string Setup, OidcTimeFault Fault);

/// <summary>The providers without a usable sign-in time, as saved in the settings section <see cref="Section"/>.</summary>
internal sealed class OidcSignInTimeSettings
{
    public const string Section = "oidcSignInTimes";

    /// <summary>By provider id.</summary>
    public Dictionary<string, OidcSignInTimeProblem> Problems { get; set; } = [];
}

/// <summary>
/// Remembers that a provider answered a confirmation without saying when they signed in (<c>auth_time</c>), or with a time
/// that shows its clock and HomePort's don't agree, so an Admin can be told on its page: HomePort can't tell whether it was
/// just now (<see cref="OidcConfirm"/>). Only a confirmation sets it, because that's what asks for the time: some providers
/// leave it out of an ordinary sign-in only. A missing time is forgotten at any answer that has one. A wrong clock is only
/// forgotten once a confirmation counts: somebody the provider still remembers has an old time that looks right.
/// </summary>
internal sealed partial class OidcSignInTimes(IServiceScopeFactory scopes, ILogger<OidcSignInTimes> logger)
{
    // As OidcConfirm.Skew for the time itself: less than this is never refused.
    private static readonly TimeSpan MaxBehind = OidcConfirm.Skew;

    /// <summary>What was wrong with its answers to confirmations, as it's set up now. Null when nothing was.</summary>
    public static async Task<OidcTimeFault?> FaultAsync(SettingsStore store, OidcPreset preset, OidcProviderSettings provider, CancellationToken cancellationToken) =>
        Fault(await store.GetAsync<OidcSignInTimeSettings>(OidcSignInTimeSettings.Section, cancellationToken), preset, provider);

    /// <summary>
    /// Whether an answer that was refused for its time was only refused because the clocks don't agree. Behind: its token was
    /// made just now, so <c>iat</c> says how far, and with that added the sign-in is a fresh one.
    /// </summary>
    public static OidcTimeFault? ClockFault(OidcPreset preset, OidcSessionInfo info, DateTimeOffset started, DateTimeOffset now)
    {
        if (info.AuthTimeAhead)
        {
            return OidcTimeFault.ClockAhead;
        }

        // Entra is known to date tokens about five minutes back with its clock right, so its iat says nothing about that.
        if (preset.IsEntra || info.AuthTime is not { } signedIn || info.Issued is not { } issued || signedIn > issued)
        {
            return null;
        }

        var behind = now.UtcDateTime - issued;
        return behind > MaxBehind && signedIn + behind >= (started - OidcConfirm.Skew).UtcDateTime ? OidcTimeFault.ClockBehind : null;
    }

    /// <summary>For the audit log, in brackets.</summary>
    public static string? AuditNote(OidcTimeFault? fault) => fault switch
    {
        OidcTimeFault.Missing => " (it didn't say when they signed in there)",
        OidcTimeFault.ClockAhead => " (its sign-in time is ahead of HomePort's clock, so HomePort can't tell whether it's fresh)",
        OidcTimeFault.ClockBehind => " (its clock is behind HomePort's, so HomePort can't tell whether it's fresh)",
        _ => null,
    };

    /// <summary>In a database context of its own and without ever failing: it's no reason to refuse a sign-in.</summary>
    /// <param name="fault">What was wrong with the time in this answer.</param>
    public async Task NoteAsync(OidcPreset preset, OidcProviderSettings provider, OidcTimeFault? fault, OidcAnswer answer, CancellationToken cancellationToken)
    {
        if (fault is not null && answer == OidcAnswer.SignIn)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var store = new SettingsStore(db, TimeProvider.System);
            if (!Changes(await FaultAsync(store, preset, provider, cancellationToken), fault, answer))
            {
                return;
            }

            await AdminWrite.RunUpkeepAsync(db, async () =>
            {
                // Set up differently by now: this was about the provider before.
                if (!await OidcConnection.IsStillAsync(db, preset.Id, OidcConnection.IdOf(provider), cancellationToken))
                {
                    return null;
                }

                var saved = await store.GetAsync<OidcSignInTimeSettings>(OidcSignInTimeSettings.Section, cancellationToken);
                if (!Changes(Fault(saved, preset, provider), fault, answer))
                {
                    return null;
                }

                if (fault is { } wrong)
                {
                    saved.Problems[preset.Id] = new OidcSignInTimeProblem(SetupOf(preset, provider), wrong);
                }
                else
                {
                    saved.Problems.Remove(preset.Id);
                }

                await store.SaveAsync(OidcSignInTimeSettings.Section, saved, cancellationToken);
                return null;
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogNotSaved(logger, exception, preset.Id);
        }
    }

    // Only a confirmation that counted, or another clock fault, takes the place of a clock fault.
    private static bool Changes(OidcTimeFault? saved, OidcTimeFault? fault, OidcAnswer answer) =>
        saved != fault && (saved is null or OidcTimeFault.Missing || answer == OidcAnswer.Confirmed || fault is OidcTimeFault.ClockAhead or OidcTimeFault.ClockBehind);

    private static OidcTimeFault? Fault(OidcSignInTimeSettings saved, OidcPreset preset, OidcProviderSettings provider) =>
        saved.Problems.TryGetValue(preset.Id, out var problem) && problem.Setup == SetupOf(preset, provider) ? problem.Fault : null;

    // Which provider this is set up with. Not its time (OidcConnection): one that's set up the same again still has the same clock.
    private static string SetupOf(OidcPreset preset, OidcProviderSettings provider) => OidcAdminRights.TargetText(preset, provider);

    [LoggerMessage(EventId = 419, Level = LogLevel.Warning, Message = "OIDC: couldn't save whether {Provider} says rightly when people signed in")]
    private static partial void LogNotSaved(ILogger logger, Exception exception, string provider);
}
