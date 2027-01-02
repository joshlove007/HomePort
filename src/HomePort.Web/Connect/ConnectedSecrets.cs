using System.Data.Common;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Connect;

/// <summary>
/// Notices when SHIP starts to refuse the secret Connect SHIP got (C29 §9 and §11): one audit entry, which raises the alert
/// (<see cref="SecurityAlerts.AuditAlerts"/>), until the secret has worked again. Only SHIP's own <c>invalid_client</c> counts, so
/// a SHIP that's away, or a proxy's page, says nothing. Nobody's account, level or settings change because of it.
/// </summary>
internal sealed partial class ConnectedSecrets(IServiceScopeFactory scopes, TimeProvider time, ShipConnectAttempts attempts, ILogger<ConnectedSecrets> logger)
{
    public const string RefusedAction = "oidc.connect-secret-refused";

    // Not under "oidc.": nobody sets this, and the config API has no key for it.
    private static string Section(string providerId) => "connect-refused." + providerId;

    internal sealed class Told
    {
        /// <summary>The <see cref="FindAsync"/> time of the secret that was told about; null once it worked again.</summary>
        public DateTime? Secret { get; set; }
    }

    /// <summary>
    /// Which secret from Connect <paramref name="provider"/> uses, or null when its secret is somebody's own. The time has to be
    /// the secret's own, so one written past the provider's page (the config API, an import) isn't taken for Connect's.
    /// Read it together with the secret.
    /// </summary>
    public static async Task<DateTime?> FindAsync(HomePortDb db, string providerId, OidcProviderSettings provider, CancellationToken cancellationToken) =>
        provider.SecretConnected is { } at && !provider.IsPublicClient && string.IsNullOrWhiteSpace(provider.ClientSecretFile) &&
        await WrittenAsync(db, providerId, cancellationToken) == at ? at : null;

    /// <summary>When the provider's stored secret was last written.</summary>
    public static Task<DateTime?> WrittenAsync(HomePortDb db, string providerId, CancellationToken cancellationToken)
    {
        var name = OidcProviderSettings.SecretName(providerId);
        return db.Secrets.AsNoTracking().Where(s => s.Name == name).Select(s => (DateTime?)s.Updated).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>SHIP answered <c>invalid_client</c> to <paramref name="secret"/>, which is null when it isn't Connect's.</summary>
    public async Task RefusedAsync(string providerId, DateTime? secret)
    {
        // While a new one is on its way SHIP has ended the old one already. If it isn't saved after all, the next refusal counts.
        if (secret is null || attempts.IsReplacing(providerId))
        {
            return;
        }

        await NoteAsync(providerId, told => told != secret, async (db, store) =>
        {
            var provider = (await OidcConfig.LoadAsync(store, CancellationToken.None)).GetProvider(providerId);
            if (await FindAsync(db, providerId, provider, CancellationToken.None) != secret)
            {
                return;
            }

            db.AuditLog.Add(new AuditEntry
            {
                Time = time.GetUtcNow().UtcDateTime,
                Action = RefusedAction,
                Detail = $"{ShipSignIn.Origin(OidcPresets.Find(providerId)!.DiscoveryUrlFor(provider))}: invalid_client",
            });
            await store.SaveAsync(Section(providerId), new Told { Secret = secret }, CancellationToken.None);
        });
    }

    /// <summary>SHIP gave a token for <paramref name="secret"/>, so the next refusal is a new one.</summary>
    public async Task WorkedAsync(string providerId, DateTime? secret)
    {
        if (secret is null)
        {
            return;
        }

        await NoteAsync(providerId, told => told == secret, async (_, store) => await store.SaveAsync(Section(providerId), new Told(), CancellationToken.None));
    }

    // Its own context and transaction, and never in the way of the sign-in or the read that noticed it. needed hears which secret was
    // told about.
    private async Task NoteAsync(string providerId, Func<DateTime?, bool> needed, Func<HomePortDb, SettingsStore, Task> note)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
            // Nearly always there's nothing to write, and then no lock is needed.
            if (!needed(await ToldAsync()))
            {
                return;
            }

            await AdminWrite.RunUpkeepAsync(db, async () =>
            {
                if (needed(await ToldAsync()))
                {
                    await note(db, store);
                    await db.SaveChangesAsync(CancellationToken.None);
                }

                return null;
            }, CancellationToken.None);

            async Task<DateTime?> ToldAsync()
            {
                try
                {
                    return (await store.GetCheckedAsync<Told>(Section(providerId), CancellationToken.None)).Secret;
                }
                catch (JsonException)
                {
                    // A damaged row counts as none: the next one written replaces it.
                    return null;
                }
            }
        }
        catch (Exception exception) when (exception is DbUpdateException or DbException or JsonException)
        {
            // The database is busy, or the settings were damaged just now: the next answer tells it again.
            LogNotNoted(logger, exception);
        }
    }

    [LoggerMessage(EventId = 1461, Level = LogLevel.Warning, Message = "HomePort couldn't note whether SHIP accepts its secret")]
    private static partial void LogNotNoted(ILogger logger, Exception exception);
}
