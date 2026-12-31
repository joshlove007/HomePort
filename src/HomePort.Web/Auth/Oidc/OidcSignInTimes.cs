using HomePort.Data;
using HomePort.Web.Admin;

namespace HomePort.Web.Auth.Oidc;

/// <summary>What was wrong with a provider's sign-in time.</summary>
/// <param name="Setup">The address and client it was set up with then. Another setup's answers say nothing about this one.</param>
/// <param name="Ahead">The time was in the future. Otherwise there was none.</param>
internal sealed record OidcSignInTimeProblem(string Setup, bool Ahead);

/// <summary>The providers without a usable sign-in time, as saved in the settings section <see cref="Section"/>.</summary>
internal sealed class OidcSignInTimeSettings
{
    public const string Section = "oidcSignInTimes";

    /// <summary>By provider id.</summary>
    public Dictionary<string, OidcSignInTimeProblem> Problems { get; set; } = [];
}

/// <summary>
/// Remembers that a provider answered a confirmation without saying when they signed in (<c>auth_time</c>), or with a time in
/// the future, so an Admin can be told on its page: HomePort can't tell whether it was just now (<see cref="OidcConfirm"/>).
/// Forgotten as soon as the provider sends a time that's right. Only a confirmation sets it, because that's what asks for the time: some providers
/// leave it out of an ordinary sign-in only.
/// </summary>
internal sealed partial class OidcSignInTimes(IServiceScopeFactory scopes, ILogger<OidcSignInTimes> logger)
{
    /// <summary>For the audit log, when the time was in the future.</summary>
    public const string AheadNote = "its sign-in time is ahead of HomePort's clock, so HomePort can't tell whether it's fresh";

    /// <summary>What was wrong with its latest answer to a confirmation, as it's set up now. Null when nothing was.</summary>
    public static async Task<OidcSignInTimeProblem?> ProblemAsync(SettingsStore store, OidcPreset preset, OidcProviderSettings provider, CancellationToken cancellationToken) =>
        Problem(await store.GetAsync<OidcSignInTimeSettings>(OidcSignInTimeSettings.Section, cancellationToken), preset, provider);

    /// <summary>In a database context of its own and without ever failing: it's no reason to refuse a sign-in.</summary>
    /// <param name="info">What the answer said.</param>
    /// <param name="confirming">Whether it answered a confirmation, which asked for it.</param>
    public async Task NoteAsync(OidcPreset preset, OidcProviderSettings provider, OidcSessionInfo info, bool confirming, CancellationToken cancellationToken)
    {
        var problem = info.AuthTime is null ? new OidcSignInTimeProblem(SetupOf(preset, provider), info.AuthTimeAhead) : null;
        if (problem is not null && !confirming)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var store = new SettingsStore(db, TimeProvider.System);
            if (await ProblemAsync(store, preset, provider, cancellationToken) == problem)
            {
                return;
            }

            await AdminWrite.RunAsync(db, async () =>
            {
                var saved = await store.GetAsync<OidcSignInTimeSettings>(OidcSignInTimeSettings.Section, cancellationToken);
                if (problem is null)
                {
                    saved.Problems.Remove(preset.Id);
                }
                else
                {
                    saved.Problems[preset.Id] = problem;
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

    private static OidcSignInTimeProblem? Problem(OidcSignInTimeSettings saved, OidcPreset preset, OidcProviderSettings provider) =>
        saved.Problems.TryGetValue(preset.Id, out var problem) && problem.Setup == SetupOf(preset, provider) ? problem : null;

    private static string SetupOf(OidcPreset preset, OidcProviderSettings provider) => $"{preset.DiscoveryUrlFor(provider)} {provider.ClientId.Trim()}";

    [LoggerMessage(EventId = 419, Level = LogLevel.Warning, Message = "OIDC: couldn't save whether {Provider} says rightly when people signed in")]
    private static partial void LogNotSaved(ILogger logger, Exception exception, string provider);
}
