using HomePort.Data;
using HomePort.Web.Admin;

namespace HomePort.Web.Auth.Oidc;

/// <summary>The providers that left out when somebody signed in, as saved in the settings section <see cref="Section"/>.</summary>
internal sealed class OidcSignInTimeSettings
{
    public const string Section = "oidcSignInTimes";

    /// <summary>By provider id: the address and client it was set up with then. Another setup's answers say nothing about this one.</summary>
    public Dictionary<string, string> Missing { get; set; } = [];
}

/// <summary>
/// Remembers that a provider confirmed somebody without saying when they signed in (<c>auth_time</c>), so an Admin can be
/// told on its page: HomePort accepts that (<see cref="OidcConfirm"/>), but can't tell whether it was just now. Forgotten as
/// soon as the provider does say it. Only a confirmation sets it, because that's what asks for the time: some providers
/// leave it out of an ordinary sign-in only.
/// </summary>
internal sealed partial class OidcSignInTimes(IServiceScopeFactory scopes, ILogger<OidcSignInTimes> logger)
{
    /// <summary>Whether the provider left it out at the latest confirmation, as it's set up now.</summary>
    public static async Task<bool> IsMissingAsync(SettingsStore store, OidcPreset preset, OidcProviderSettings provider, CancellationToken cancellationToken) =>
        IsMissing(await store.GetAsync<OidcSignInTimeSettings>(OidcSignInTimeSettings.Section, cancellationToken), preset, provider);

    /// <summary>In a database context of its own and without ever failing: it's no reason to refuse a sign-in.</summary>
    /// <param name="said">Whether this answer said when they signed in.</param>
    /// <param name="confirming">Whether it answered a confirmation, which asked for it.</param>
    public async Task NoteAsync(OidcPreset preset, OidcProviderSettings provider, bool said, bool confirming, CancellationToken cancellationToken)
    {
        if (!said && !confirming)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var store = new SettingsStore(db, TimeProvider.System);
            if (await IsMissingAsync(store, preset, provider, cancellationToken) != said)
            {
                return;
            }

            await AdminWrite.RunAsync(db, async () =>
            {
                var saved = await store.GetAsync<OidcSignInTimeSettings>(OidcSignInTimeSettings.Section, cancellationToken);
                if (said)
                {
                    saved.Missing.Remove(preset.Id);
                }
                else
                {
                    saved.Missing[preset.Id] = SetupOf(preset, provider);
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

    private static bool IsMissing(OidcSignInTimeSettings saved, OidcPreset preset, OidcProviderSettings provider) =>
        saved.Missing.TryGetValue(preset.Id, out var setup) && setup == SetupOf(preset, provider);

    private static string SetupOf(OidcPreset preset, OidcProviderSettings provider) => $"{preset.DiscoveryUrlFor(provider)} {provider.ClientId.Trim()}";

    [LoggerMessage(EventId = 419, Level = LogLevel.Warning, Message = "OIDC: couldn't save whether {Provider} says when people signed in")]
    private static partial void LogNotSaved(ILogger logger, Exception exception, string provider);
}
