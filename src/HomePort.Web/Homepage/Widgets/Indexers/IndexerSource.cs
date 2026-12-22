using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Indexers;
using HomePort.Integrations.Jackett;
using HomePort.Integrations.Prowlarr;
using Microsoft.AspNetCore.DataProtection;

namespace HomePort.Web.Homepage.Widgets.Indexers;

/// <summary>How sending a result on went, for both apps.</summary>
internal enum IndexerSendOutcome
{
    Sent,

    /// <summary>The link or token wasn't one of this app's results (another host, forged, expired).</summary>
    Invalid,

    Refused,

    /// <summary>Prowlarr no longer has the release cached: search again.</summary>
    Expired,

    Failed,
}

/// <summary>
/// The saved settings and API key of Jackett or Prowlarr, and the calls the search routes make with them: a search, and
/// sending a result on. Searches aren't cached (each is someone's own), the card's reading is (see the widgets' feeds).
/// </summary>
internal static class IndexerSource
{
    /// <summary>How long a Prowlarr release token works: Prowlarr keeps a search's releases for 30 minutes.</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(30);

    private const string TokenPurpose = "HomePort.Homepage.Prowlarr.Release";

    /// <summary>The saved settings and API key, read as one snapshot (<see cref="SettingsSnapshot"/>) that has ended when this returns.</summary>
    public static Task<(IndexerSettings Settings, string? ApiKey)> ReadSavedAsync(IServiceProvider services, IndexerApp app, CancellationToken cancellationToken) =>
        SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () =>
        (
            await services.GetRequiredService<SettingsStore>().GetAsync<IndexerSettings>(app.Section, cancellationToken),
            await services.GetRequiredService<SecretStore>().GetAsync(app.ApiKeySecret, cancellationToken)
        ), cancellationToken);

    /// <summary>The request's snapshot (<see cref="HomepageWidgetContext.SnapshotAsync"/>): what the gate checked is what is used.</summary>
    public static Task<(IndexerSettings Settings, string? ApiKey)> ReadSavedAsync(HomepageWidgetContext context, IndexerApp app) =>
        context.SnapshotAsync(() => ReadSavedAsync(context.Services, app, context.Aborted));

    /// <summary>Organizr's not_empty check: the URL key, then the API key's.</summary>
    public static string? MissingSetting(IndexerApp app, IndexerSettings settings, string? apiKey) =>
        settings.Server() is null ? app.UrlKey : string.IsNullOrEmpty(apiKey) ? app.TokenKey : null;

    /// <summary>A key that can go in a header or a query string: printable ASCII without spaces.</summary>
    public static bool IsUsableKey(string? apiKey) => ProwlarrClient.IsUsableKey(apiKey);

    public static JackettClient Jackett(IServiceProvider services, IntegrationServer server) =>
        services.GetRequiredService<IntegrationClients>().Create<JackettClient>(IndexerApp.Jackett.ClientName, server);

    public static ProwlarrClient Prowlarr(IServiceProvider services, IntegrationServer server) =>
        services.GetRequiredService<IntegrationClients>().Create<ProwlarrClient>(IndexerApp.Prowlarr.ClientName, server);

    /// <summary>One search with the saved settings. Throws when the app can't be reached or doesn't answer in time.</summary>
    public static Task<IndexerSearchAnswer> SearchAsync(IServiceProvider services, IndexerApp app, IntegrationServer server, string apiKey, string query, CancellationToken cancellationToken) =>
        app == IndexerApp.Jackett
            ? Jackett(services, server).SearchAsync(apiKey, query, cancellationToken)
            : Prowlarr(services, server).SearchAsync(apiKey, query, cancellationToken);

    /// <summary>
    /// What a browser sends back to have a result sent on: Jackett's blackhole link without the API key, or a token for a
    /// Prowlarr release (which names it by a guid that can hold a tracker passkey, so the guid itself never leaves). A
    /// token only works with the server and API key that found the release (<see cref="Protector"/>). Null when the
    /// result can't be sent.
    /// </summary>
    public static string? SendKey(IServiceProvider services, IndexerApp app, IntegrationServer server, string apiKey, IndexerRelease release)
    {
        if (app == IndexerApp.Jackett)
        {
            return release.BlackholeLink;
        }

        if (release.ReleaseId is not { } releaseId || release.IndexerId is not { } indexerId)
        {
            return null;
        }

        return Protector(services, server, apiKey).Protect(string.Create(CultureInfo.InvariantCulture, $"{indexerId}\n{releaseId}"), TokenLifetime);
    }

    /// <summary>
    /// Sends a result on with the saved settings: Jackett's blackhole link (checked to be Jackett's own blackhole route on
    /// the configured host) or a Prowlarr release token. Throws when the app can't be reached.
    /// </summary>
    public static async Task<(IndexerSendOutcome Outcome, string? Indexer)> SendAsync(
        IServiceProvider services, IndexerApp app, IntegrationServer server, string apiKey, string? key, CancellationToken cancellationToken)
    {
        if (app == IndexerApp.Jackett)
        {
            if (JackettClient.ParseBlackholeLink(server.BaseUri, key) is not { } link)
            {
                return (IndexerSendOutcome.Invalid, null);
            }

            var saved = await Jackett(services, server).SendToBlackholeAsync(apiKey, link, cancellationToken);
            return (saved switch
            {
                JackettBlackholeOutcome.Saved => IndexerSendOutcome.Sent,
                JackettBlackholeOutcome.Refused => IndexerSendOutcome.Refused,
                _ => IndexerSendOutcome.Failed,
            }, link.Indexer);
        }

        if (ReadToken(services, server, apiKey, key) is not { } release)
        {
            return (IndexerSendOutcome.Invalid, null);
        }

        var grabbed = await Prowlarr(services, server).GrabAsync(apiKey, release.ReleaseId, release.IndexerId, cancellationToken);
        return (grabbed switch
        {
            ProwlarrGrabOutcome.Sent => IndexerSendOutcome.Sent,
            ProwlarrGrabOutcome.Refused => IndexerSendOutcome.Refused,
            ProwlarrGrabOutcome.Expired => IndexerSendOutcome.Expired,
            _ => IndexerSendOutcome.Failed,
        }, release.IndexerId.ToString(CultureInfo.InvariantCulture));
    }

    private static (int IndexerId, string ReleaseId)? ReadToken(IServiceProvider services, IntegrationServer server, string apiKey, string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 16 * 1024)
        {
            return null;
        }

        try
        {
            var parts = Protector(services, server, apiKey).Unprotect(token.Trim()).Split('\n', 2);
            return parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 && parts[1].Length > 0
                ? (id, parts[1])
                : null;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            // Forged, damaged, expired, or made for another server or API key.
            return null;
        }
    }

    /// <summary>
    /// The token protector for one connection: its purpose includes a hash of the server, its certificate options and
    /// the API key, so a token from a search on one Prowlarr can't send that release's guid (which may hold a passkey)
    /// to another after the settings change. Only the hash goes into the purpose, never the key.
    /// </summary>
    private static ITimeLimitedDataProtector Protector(IServiceProvider services, IntegrationServer server, string apiKey)
    {
        var connection = string.Join('\n', server.BaseUri.AbsoluteUri, server.DisableCertCheck, server.UseCustomCertificate, apiKey);
        var binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection)));
        return services.GetRequiredService<IDataProtectionProvider>().CreateProtector(TokenPurpose, binding).ToTimeLimitedDataProtector();
    }
}
