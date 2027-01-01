using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Admin;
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

        await AdminWrite.RunAsync(db, async () =>
        {
            foreach (var row in await db.Settings.Where(s => sections.Contains(s.Name)).ToListAsync(cancellationToken))
            {
                if (Without(row, now) is { } settings)
                {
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
        try
        {
            return JsonNode.Parse(row.Json) is JsonObject settings &&
                (settings[Property] is not JsonValue saved || (saved.TryGetValue<DateTime>(out var time) && ClockAhead.IsAhead(time, now))) ? settings : null;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // ArgumentException: the same name twice, from an edit by hand.
            return null;
        }
    }
}
