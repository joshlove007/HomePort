using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Since when a provider has the address, tenant and client it has now (<see cref="OidcProviderSettings.ConnectionChanged"/>).
/// A session doesn't say which address its <c>sid</c> came from, so one from before that time is never named to the provider
/// (<see cref="ShipDirectory.ShipActivity"/>). <see cref="OidcAdminRights.ForgetTrust(OidcPreset, OidcProviderSettings, OidcProviderSettings, DateTime, OidcProviderSettings?)"/>
/// writes it with the change itself, also for a change back.
/// </summary>
internal static class OidcConnection
{
    public const string Property = "connectionChanged";

    /// <summary>
    /// Which connection <paramref name="provider"/> (as saved) has, for a sign-in to carry while it waits at the provider or for a
    /// code: its time, which every change gives another. Once it isn't the same any more, the answer came from somewhere else.
    /// </summary>
    public static string IdOf(OidcProviderSettings provider) =>
        provider.ConnectionChanged is { } changed ? changed.Ticks.ToString(CultureInfo.InvariantCulture) : "none";

    /// <summary>
    /// Throws <see cref="OidcConnectionChangedException"/> once <paramref name="providerId"/> has another connection than
    /// <paramref name="expected"/>, read from the database. Whoever saves what a provider answered asks inside the write
    /// lock it saves in: a change then comes before, and nothing is saved, or after, like any change made later.
    /// </summary>
    public static async Task CheckAsync(HomePortDb db, string providerId, string expected, CancellationToken cancellationToken)
    {
        if (!await IsStillAsync(db, providerId, expected, cancellationToken))
        {
            throw new OidcConnectionChangedException();
        }
    }

    /// <summary>As <see cref="CheckAsync"/>, for what is just left out then.</summary>
    public static async Task<bool> IsStillAsync(HomePortDb db, string providerId, string expected, CancellationToken cancellationToken) =>
        IdOf(await new SettingsStore(db, TimeProvider.System).GetAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor(providerId), cancellationToken)) == expected;

    /// <summary>For the person whose sign-in it ends.</summary>
    public const string ChangedMeanwhile = "The settings for this sign-in changed while you were signing in. Please sign in again.";

    /// <summary>
    /// Providers set up before HomePort kept the time get this start's: nobody knows what changed before, so who is signed in
    /// counts from their next sign-in. A restored backup's do too (<c>PendingRestore</c> takes them out).
    /// </summary>
    public static async Task StartAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        var sections = OidcPresets.All.Select(p => OidcProviderSettings.SectionFor(p.Id)).ToList();
        if ((await db.Settings.AsNoTracking().Where(s => sections.Contains(s.Name)).ToListAsync(cancellationToken)).All(row => Without(row, now) is null))
        {
            return;
        }

        // HomePort's own note, so a provider with something else that can't be read keeps no other from getting it.
        await AdminWrite.RunUpkeepAsync(db, async () =>
        {
            foreach (var row in await db.Settings.Where(s => sections.Contains(s.Name)).ToListAsync(cancellationToken))
            {
                if (Without(row, now) is { } settings)
                {
                    if (settings[Property] is JsonArray or JsonObject)
                    {
                        db.AuditLog.Add(new AuditEntry { Time = now, Action = SettingsRepair.Action, Detail = SettingsRepair.Words(row.Name, [Property]) + "; HomePort did it as it started" });
                    }

                    settings[Property] = await ProviderConnection.ChangedAtAsync(db, row.Name, now, cancellationToken);
                    // Not Updated: nobody saved the provider, and a confirmed second step only counts until somebody does.
                    row.Json = settings.ToJsonString();
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    // The settings when they have no time yet, or one from a clock that ran ahead; null when theirs is fine, or they can't be read.
    private static JsonObject? Without(SettingsSection row, DateTime now)
    {
        return SettingsJson.ParseObject(row.Json) is { } settings &&
            (settings[Property] is not JsonValue saved || (saved.TryGetValue<DateTime>(out var time) && ClockAhead.IsAhead(time, now))) ? settings : null;
    }
}

/// <summary>
/// The provider has another address, tenant or client than the one that answered. That says nothing about the person: a
/// sign-in starts again, and a re-check keeps the session and asks later.
/// </summary>
internal sealed class OidcConnectionChangedException() : OidcSignInException(OidcConnection.ChangedMeanwhile);

/// <summary>
/// What one answer from a provider is handled with: all settings, the provider's client <paramref name="Secret"/> and which
/// <paramref name="Connection"/> they're for, read together (<see cref="SettingsSnapshot"/>). Nothing looks the secret up
/// again later, so it only ever goes to the address it was saved with.
/// </summary>
internal sealed record OidcSnapshot(OidcConfig Config, string Connection, string? Secret)
{
    /// <summary>Which secret from Connect SHIP it is, if it is one (<see cref="Connect.ConnectedSecrets.FindAsync"/>).</summary>
    public DateTime? Connected { get; init; }

    /// <summary>There is a secret from Connect SHIP, but HomePort can't read it (after a restore, say). SHIP never gets to judge it then.</summary>
    public bool ConnectedUnreadable { get; init; }

    public static Task<OidcSnapshot> ReadAsync(IServiceProvider services, string providerId, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        {
            var config = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
            var provider = config.GetProvider(providerId);
            var file = string.IsNullOrWhiteSpace(provider.ClientSecretFile) ? null : provider.ClientSecretFile.Trim();
            // Only when it's sent: a file that doesn't answer mustn't hold up a sign-in that goes without it.
            var unused = provider.IsPublicClient || (OidcPresets.Find(providerId) is { IsEntra: true } && provider.UsesCertificate);
            var secret = unused ? null
                : await services.GetRequiredService<SecretStore>().ResolveAsync(OidcProviderSettings.SecretName(providerId), file, cancellationToken);
            var connected = await Connect.ConnectedSecrets.FindAsync(services.GetRequiredService<HomePortDb>(), providerId, provider, cancellationToken);
            var unreadable = connected is not null && string.IsNullOrEmpty(secret);
            return new OidcSnapshot(config, OidcConnection.IdOf(provider), secret) { Connected = unreadable ? null : connected, ConnectedUnreadable = unreadable };
        }, cancellationToken);

    // The generated ToString would print the secret.
    public override string ToString() => $"OidcSnapshot {{ {Connection} }}";
}
