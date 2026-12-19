using System.Net;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Trakt;
using HomePort.Web.Admin;
using HomePort.Web.Hosting;

namespace HomePort.Web.Homepage.Widgets.Trakt;

/// <summary>
/// Keeps the linked Trakt account's access token usable: renews it with the refresh token a day before it runs out, or
/// when Trakt refuses it, and stores the new pair (Trakt replaces the refresh token on every renewal). One renewal at a
/// time for the whole app, re-reading the stored tokens first, so viewers arriving together never spend the same refresh
/// token twice (the second use would fail and lose the account). After a failed renewal it waits
/// <see cref="RetryAfter"/> before trying again. The tokens never leave the server.
/// </summary>
internal sealed partial class TraktTokenKeeper(IServiceScopeFactory scopes, TimeProvider time, HomePortOptions options, ILogger<TraktTokenKeeper> logger) : IDisposable
{
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(1);

    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    /// <summary>What Trakt's docs give for apps that show the code instead of redirecting; the last resort for renewal.</summary>
    public const string OutOfBandRedirect = "urn:ietf:wg:oauth:2.0:oob";

    private readonly SemaphoreSlim _renewing = new(1, 1);
    private DateTimeOffset? _failedAt;

    /// <summary>
    /// The access token to send: <paramref name="saved"/>'s, or a renewed one when it runs out within
    /// <see cref="RenewBefore"/> or Trakt <paramref name="refused"/> it. Null when Trakt refused it and it can't be renewed:
    /// the account has to be linked again. Throws when Trakt can't be reached to renew a refused token.
    /// </summary>
    public async Task<string?> AccessTokenAsync(IntegrationClients clients, TraktSaved saved, bool refused, CancellationToken cancellationToken)
    {
        if (!refused && !RunsOutSoon(saved.Settings))
        {
            return saved.AccessToken;
        }

        await _renewing.WaitAsync(cancellationToken);
        try
        {
            TraktSaved current;
            await using (var scope = scopes.CreateAsyncScope())
            {
                current = await TraktFeed.ReadSavedAsync(scope.ServiceProvider, cancellationToken);
            }

            // Someone renewed (or linked) while this one waited.
            if (!string.IsNullOrEmpty(current.AccessToken) && current.AccessToken != saved.AccessToken)
            {
                return current.AccessToken;
            }

            var keep = refused ? null : current.AccessToken;
            var clientId = current.Settings.ClientId.Trim();
            if (string.IsNullOrEmpty(current.RefreshToken) || string.IsNullOrEmpty(current.ClientSecret) || clientId.Length == 0 ||
                (_failedAt is { } failed && time.GetUtcNow() - failed < RetryAfter))
            {
                return keep;
            }

            var answer = await clients.Create<TraktClient>(TraktFeed.ClientName, TraktFeed.Server)
                .RefreshAsync(clientId, current.ClientSecret, current.RefreshToken, RedirectUri(current.Settings), cancellationToken);
            if (answer.Tokens is not { } tokens)
            {
                _failedAt = time.GetUtcNow();
                LogRenewFailed(logger, (int)answer.Status);
                return answer.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || !refused
                    ? keep
                    : throw new HttpRequestException("Trakt didn't renew the tokens.");
            }

            _failedAt = null;
            await StoreAsync(tokens, current.RefreshToken, null, cancellationToken);
            LogRenewed(logger);
            return tokens.AccessToken;
        }
        finally
        {
            _renewing.Release();
        }
    }

    /// <summary>
    /// Stores a new token pair and its expiry. With <paramref name="replacing"/>, only while the stored refresh token is
    /// still that one, so a renewal racing an admin linking another account never overwrites the new link. With
    /// <paramref name="redirectUri"/> (linking), also the redirect URI they were issued for.
    /// </summary>
    public async Task StoreAsync(TraktTokens tokens, string? replacing, string? redirectUri, CancellationToken cancellationToken, Func<HomePortDb, Task>? alsoInTransaction = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var secrets = services.GetRequiredService<SecretStore>();
        var settings = services.GetRequiredService<SettingsStore>();
        await AdminWrite.RunAsync(db, async () =>
        {
            if (replacing is not null && await secrets.GetAsync(TraktSettings.RefreshTokenSecret, cancellationToken) != replacing)
            {
                return null;
            }

            await secrets.SetAsync(TraktSettings.AccessTokenSecret, tokens.AccessToken, cancellationToken);
            await secrets.SetAsync(TraktSettings.RefreshTokenSecret, tokens.RefreshToken, cancellationToken);
            var section = await settings.GetAsync<Dictionary<string, JsonNode?>>(TraktSettings.Section, cancellationToken);
            section["accessTokenExpires"] = tokens.ExpiresAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            if (redirectUri is not null)
            {
                section["redirectUri"] = redirectUri;
            }

            await settings.SaveAsync(TraktSettings.Section, section, cancellationToken);
            if (alsoInTransaction is not null)
            {
                await alsoInTransaction(db);
            }

            return null;
        }, cancellationToken);
    }

    public void Dispose() => _renewing.Dispose();

    private bool RunsOutSoon(TraktSettings settings) =>
        TraktFeed.Expiry(settings.AccessTokenExpires) is { } expires && expires - time.GetUtcNow() < RenewBefore;

    /// <summary>
    /// The redirect URI to renew with: the one the account was linked with, else HomePort's callback at its public URL
    /// (an account imported from Organizr), else the out-of-band one.
    /// </summary>
    private string RedirectUri(TraktSettings settings) =>
        settings.RedirectUri is { Length: > 0 } saved ? saved
        : options.PublicUrl is { Length: > 0 } publicUrl ? TraktOAuth.RedirectUri(publicUrl.Trim().TrimEnd('/') + "/")
        : OutOfBandRedirect;

    [LoggerMessage(Level = LogLevel.Information, Message = "Renewed the Trakt tokens.")]
    private static partial void LogRenewed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Trakt didn't renew the tokens ({Status}); the account may have to be linked again.")]
    private static partial void LogRenewFailed(ILogger logger, int status);
}
