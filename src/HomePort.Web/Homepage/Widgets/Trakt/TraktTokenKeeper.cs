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

    /// <summary>How long one renewal (Trakt's answer and storing the new pair) may take, whoever is waiting for it.</summary>
    public static readonly TimeSpan RenewTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _renewing = new(1, 1);

    /// <summary>The last failed renewal, and whether Trakt said no for good (400/401) rather than "not now".</summary>
    private (DateTimeOffset At, bool Definitive)? _failed;

    /// <summary>
    /// The access token to send: <paramref name="saved"/>'s, or a renewed one when it runs out within
    /// <see cref="RenewBefore"/> or Trakt <paramref name="refused"/> it. Null only when Trakt refused it and turned the
    /// renewal down for good: the account has to be linked again. Throws <see cref="HttpRequestException"/> when a refused
    /// token can't be renewed right now (Trakt down, slow or unreachable), so the card says so and tries again later.
    /// Uses its own services and deadline, never the request's: a viewer leaving can't break the renewal for everyone.
    /// </summary>
    public async Task<string?> AccessTokenAsync(TraktSaved saved, bool refused, CancellationToken cancellationToken)
    {
        if (!refused && !RunsOutSoon(saved.Settings))
        {
            return saved.AccessToken;
        }

        await _renewing.WaitAsync(cancellationToken);
        try
        {
            using var deadline = new CancellationTokenSource(RenewTimeout);
            await using var scope = scopes.CreateAsyncScope();
            var current = await TraktFeed.ReadSavedAsync(scope.ServiceProvider, deadline.Token);

            // Someone renewed (or linked) while this one waited.
            if (!string.IsNullOrEmpty(current.AccessToken) && current.AccessToken != saved.AccessToken)
            {
                return current.AccessToken;
            }

            var clientId = current.Settings.ClientId.Trim();
            if (string.IsNullOrEmpty(current.RefreshToken) || string.IsNullOrEmpty(current.ClientSecret) || clientId.Length == 0)
            {
                return refused ? null : current.AccessToken;
            }

            if (_failed is { } failed && time.GetUtcNow() - failed.At < RetryAfter)
            {
                return Failed(refused, failed.Definitive, current.AccessToken);
            }

            TraktTokenAnswer answer;
            try
            {
                answer = await scope.ServiceProvider.GetRequiredService<IntegrationClients>().Create<TraktClient>(TraktFeed.ClientName, TraktFeed.Server)
                    .RefreshAsync(clientId, current.ClientSecret, current.RefreshToken, RedirectUri(current.Settings), deadline.Token);
            }
            catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
            {
                _failed = (time.GetUtcNow(), false);
                LogRenewUnreachable(logger, exception.GetType().Name);
                return Failed(refused, definitive: false, current.AccessToken);
            }

            if (answer.Tokens is not { } tokens)
            {
                var definitive = answer.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized;
                _failed = (time.GetUtcNow(), definitive);
                LogRenewFailed(logger, (int)answer.Status);
                return Failed(refused, definitive, current.AccessToken);
            }

            _failed = null;
            // Trakt has replaced the refresh token now: storing the new one mustn't depend on anyone still waiting.
            await StoreAsync(tokens, current.RefreshToken, null, CancellationToken.None);
            LogRenewed(logger);
            return tokens.AccessToken;
        }
        finally
        {
            _renewing.Release();
        }
    }

    /// <summary>
    /// After a failed renewal: a token Trakt didn't refuse is still worth trying; a refused one means the account must be
    /// linked again when Trakt said no for good (null), else "try later" (thrown, so it's never read as wrong credentials).
    /// </summary>
    private static string? Failed(bool refused, bool definitive, string? current) =>
        !refused ? current
        : definitive ? null
        : throw new HttpRequestException("Trakt couldn't renew the tokens right now.");
    /// <summary>
    /// Stores a new token pair and its expiry. With <paramref name="replacing"/>, only while the stored refresh token is
    /// still that one, so a renewal racing an admin linking another account never overwrites the new link. With
    /// <paramref name="redirectUri"/> (linking), also the redirect URI they were issued for. Linking is somebody's change, so
    /// it can be refused; a renewal is HomePort's own.
    /// </summary>
    public async Task<AdminError?> StoreAsync(TraktTokens tokens, string? replacing, string? redirectUri, CancellationToken cancellationToken, Func<HomePortDb, Task>? alsoInTransaction = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<HomePortDb>();
        var secrets = services.GetRequiredService<SecretStore>();
        var settings = services.GetRequiredService<SettingsStore>();
        async Task<AdminError?> SaveAsync()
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
        }

        return replacing is null ? await AdminWrite.RunAsync(db, SaveAsync, cancellationToken) : await AdminWrite.RunUpkeepAsync(db, SaveAsync, cancellationToken);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Trakt couldn't be reached to renew the tokens ({Error}); trying again later.")]
    private static partial void LogRenewUnreachable(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Trakt didn't renew the tokens ({Status}); the account may have to be linked again.")]
    private static partial void LogRenewFailed(ILogger logger, int status);
}
