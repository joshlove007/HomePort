using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>Whether SHIP takes what HomePort tells it, for SHIP's page.</summary>
internal enum ShipActivityState
{
    /// <summary>Nobody who signed in with SHIP used HomePort since it started.</summary>
    NotTried,

    On,

    /// <summary>SHIP doesn't allow it for HomePort, or is too old to know it.</summary>
    NotAllowed,

    /// <summary>SHIP can't read what HomePort sends: one of the two is too old. What was refused is never sent again.</summary>
    NotUnderstood,

    /// <summary>SHIP has trouble or can't be reached. HomePort tries again soon.</summary>
    Trouble,
}

/// <summary>
/// Settings section <c>ship.activity</c>, kept by HomePort itself: the connection to SHIP in use and since when. Sessions don't
/// say which address their <c>sid</c> came from, so one from before <see cref="Since"/> is never named to this SHIP.
/// </summary>
internal sealed class ShipActivityConnection
{
    public const string Section = "ship.activity";

    public string Provider { get; set; } = string.Empty;

    public string Issuer { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public DateTime Since { get; set; }
}

/// <summary>
/// Using HomePort counts as using SHIP (the suite's contract C30, docs/suite/session-activity.md): once a minute this tells
/// SHIP which of its sessions a person used in HomePort, so SHIP doesn't sign them out for being idle. Only what a person
/// did is noted (<see cref="ShipActivityEndpoints"/>), and noting never waits. Who may be named is looked up as it's sent: a
/// session that ended or is behind the lock screen, one from another way in and one from before the connection to SHIP
/// changed is left out. Only the connection is saved (<see cref="ShipActivityConnection"/>).
/// </summary>
internal sealed partial class ShipActivity(IServiceScopeFactory scopes, IHttpClientFactory clients, TimeProvider time, ILogger<ShipActivity> logger) : IDisposable
{
    public const string Scope = "ship.session.activity";

    /// <summary>What SHIP calls the switch for it, per app under Settings, Apps (sign in with SHIP).</summary>
    public const string Switch = "Keep SHIP sign-ins alive while people use this app";

    public const string Path = "/api/session/v1/activity";
    public const int MaxSessions = 100;
    public const int MaxNotes = 10_000;

    /// <summary>At most one round in this time.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>Older than this isn't sent any more: SHIP wouldn't use it.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    /// <summary>How long HomePort leaves SHIP alone after a no. Changing the connection in HomePort ends the wait.</summary>
    public static readonly TimeSpan AfterNo = TimeSpan.FromHours(1);

    private const string Client = nameof(ShipActivity);

    private readonly ConcurrentDictionary<string, DateTime> _notes = new(StringComparer.Ordinal);

    // Only one round at a time touches these. Waits are measured, not read off the clock: somebody may set that back.
    private readonly SemaphoreSlim _round = new(1, 1);
    private ShipFeedTarget? _target;
    private (string Value, long From, TimeSpan For)? _token;
    private (long From, TimeSpan For)? _wait;
    private int _troubles;
    private volatile int _state;

    public ShipActivityState State => (ShipActivityState)_state;

    public void Dispose() => _round.Dispose();

    private enum Answer
    {
        Taken,
        Refused,
        No,
        NotUnderstood,
        Trouble,
    }

    public static void Add(IServiceCollection services)
    {
        services.AddHttpClient(Client, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 64 * 1024;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<ShipActivity>();
        services.AddHostedService<ShipActivityWorker>();
    }

    /// <summary>Notes that a person used this HomePort session <paramref name="ago"/>. Never waits.</summary>
    public void Note(string sessionId, TimeSpan ago)
    {
        if (ago < TimeSpan.Zero || ago >= MaxAge || (_notes.Count >= MaxNotes && !_notes.ContainsKey(sessionId)))
        {
            return;
        }

        var at = time.GetUtcNow().UtcDateTime - ago;
        _notes.AddOrUpdate(sessionId, at, (_, noted) => noted > at && !ClockAhead.IsAhead(noted, at) ? noted : at);
    }

    /// <summary>One round: tells SHIP about everything noted since the last, or keeps it while SHIP asked for time.</summary>
    internal async Task RoundAsync(CancellationToken cancellationToken)
    {
        await _round.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var note in _notes.Where(note => now - note.Value >= MaxAge))
            {
                _notes.TryRemove(note);
            }

            // Also with nothing to send: a change of the connection has to be seen soon, for the page and for SinceAsync.
            await using var scope = scopes.CreateAsyncScope();
            var target = await TargetAsync(scope.ServiceProvider, cancellationToken);
            if (target != _target)
            {
                // Another connection: what the last one said no longer counts.
                (_target, _token, _wait, _troubles) = (target, null, null, 0);
                _state = (int)ShipActivityState.NotTried;
            }

            if (target is null)
            {
                _notes.Clear();
                return;
            }

            var since = await SinceAsync(scope.ServiceProvider, target, now, cancellationToken);
            if (_notes.IsEmpty)
            {
                return;
            }

            if (_wait is { } wait && time.GetElapsedTime(wait.From) < wait.For)
            {
                return;
            }

            var batch = _notes.ToArray();
            foreach (var chunk in batch.Chunk(MaxSessions))
            {
                if (!await SendAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), target, since, chunk, cancellationToken))
                {
                    return;
                }
            }
        }
        finally
        {
            _round.Release();
        }
    }

    private static async Task<ShipFeedTarget?> TargetAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var (target, _) = await ShipFeedTarget.FindAsync(services, cancellationToken);
        return target is not null && (await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken)).IsUsable(target.ProviderId) ? target : null;
    }

    /// <summary>
    /// Since when HomePort signs people in with this connection. The first time that's when the provider was last saved. A
    /// change counts from when it's seen, which is never too early: who signed in just before that is named after the next sign-in.
    /// </summary>
    private static async Task<DateTime> SinceAsync(IServiceProvider services, ShipFeedTarget target, DateTime now, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var known = await store.GetAsync<ShipActivityConnection>(ShipActivityConnection.Section, cancellationToken);
        if (known.Provider == target.ProviderId && known.Issuer == target.Issuer && known.ClientId == target.ClientId)
        {
            return known.Since;
        }

        var since = now;
        if (known.Provider.Length == 0)
        {
            var section = OidcProviderSettings.SectionFor(target.ProviderId);
            since = await services.GetRequiredService<HomePortDb>().Settings.AsNoTracking().Where(s => s.Name == section).Select(s => (DateTime?)s.Updated).FirstOrDefaultAsync(cancellationToken) ?? now;
        }

        await store.SaveAsync(
            ShipActivityConnection.Section,
            new ShipActivityConnection { Provider = target.ProviderId, Issuer = target.Issuer, ClientId = target.ClientId, Since = since },
            cancellationToken);
        return since;
    }

    // False once SHIP doesn't want more for now. What wasn't sent stays noted.
    private async Task<bool> SendAsync(HomePortDb db, ShipFeedTarget target, DateTime since, KeyValuePair<string, DateTime>[] notes, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ids = notes.Select(note => note.Key).ToList();
        var method = OidcSessionInfo.MethodFor(target.ProviderId);
        // The sid as it is now: confirming it's you or a re-check at SHIP may have given the session a newer one.
        var sids = await db.Sessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id) && s.Method == method && s.Created > since && s.ProviderSid != null && !s.Revoked && !s.ScreenLocked && s.Expires > now && !s.User!.Locked && !s.User.Disabled)
            .ToDictionaryAsync(s => s.Id, s => s.ProviderSid!, cancellationToken);
        foreach (var note in notes.Where(note => !sids.TryGetValue(note.Key, out var sid) || !OidcSessionInfo.IsRawSid(sid)))
        {
            sids.Remove(note.Key);
            _notes.TryRemove(note);
        }

        var sent = notes.Where(note => sids.ContainsKey(note.Key)).ToList();
        if (sent.Count == 0)
        {
            return true;
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            sessions = sent.GroupBy(note => sids[note.Key], StringComparer.Ordinal).Select(same => new { sid = same.Key, at = same.Max(note => note.Value < now ? note.Value : now) }),
        });
        var (answer, retryAfter) = await TellAsync(target, body, cancellationToken);
        switch (answer)
        {
            case Answer.Taken:
                (_wait, _troubles) = (null, 0);
                _state = (int)ShipActivityState.On;
                foreach (var note in sent)
                {
                    // Only as it was sent: a newer click meanwhile stays for the next round.
                    _notes.TryRemove(note);
                }

                return true;
            case Answer.No or Answer.NotUnderstood:
                // What was refused is dropped for good. The next try has new activity, and notices a SHIP that was updated.
                _wait = (time.GetTimestamp(), AfterNo);
                _state = (int)(answer == Answer.No ? ShipActivityState.NotAllowed : ShipActivityState.NotUnderstood);
                _notes.Clear();
                return false;
            default:
                // SHIP says how long, and that counts in full; without it a little longer each time, up to ten minutes.
                var wait = retryAfter ?? TimeSpan.FromMinutes(Math.Min(10, 1 << Math.Min(_troubles, 4)));
                _troubles++;
                _wait = (time.GetTimestamp(), wait);
                _state = (int)ShipActivityState.Trouble;
                return false;
        }
    }

    private async Task<(Answer Answer, TimeSpan? RetryAfter)> TellAsync(ShipFeedTarget target, byte[] body, CancellationToken cancellationToken)
    {
        var http = clients.CreateClient(Client);
        try
        {
            for (var again = false; ; again = true)
            {
                if (_token is not { } token || time.GetElapsedTime(token.From) >= token.For)
                {
                    var (given, answer, later) = await TokenAsync(http, target, cancellationToken);
                    if (given is null)
                    {
                        return (answer, later);
                    }

                    _token = token = given.Value;
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target.Issuer + Path)) { Content = new ByteArrayContent(body) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                // Only here: at the token address a 400 is how SHIP says the switch is off.
                var said = response.StatusCode == HttpStatusCode.BadRequest ? Answer.NotUnderstood : Read(response);
                if (said == Answer.NotUnderstood)
                {
                    LogAnswer(logger, (int)response.StatusCode);
                }

                if (said != Answer.Refused)
                {
                    return (said, RetryAfter(response));
                }

                _token = null;
                if (again)
                {
                    LogAnswer(logger, (int)response.StatusCode);
                    return (Answer.Trouble, RetryAfter(response));
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // The type only: a message could name the address, never more.
            var error = exception.GetType().Name;
            LogUnreachable(logger, error);
            return (Answer.Trouble, null);
        }
    }

    private async Task<((string Value, long From, TimeSpan For)? Token, Answer Answer, TimeSpan? RetryAfter)> TokenAsync(HttpClient http, ShipFeedTarget target, CancellationToken cancellationToken)
    {
        var from = time.GetTimestamp();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["scope"] = Scope,
            ["client_id"] = target.ClientId,
            ["client_secret"] = target.Secret,
        });
        using var response = await http.PostAsync(new Uri(target.Issuer + "/oidc/token"), content, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // A wrong scope, client or secret: only an admin can put that right.
            var answer = Read(response) == Answer.Trouble ? Answer.Trouble : Answer.No;
            return (null, answer, RetryAfter(response));
        }

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            // The token goes in a header, so it has to look like one.
            if (OidcHttp.StringOf(document.RootElement, "access_token") is { Length: > 0 and <= 8192 } token && token.All(c => c is > ' ' and < '\x7f'))
            {
                var seconds = document.RootElement.TryGetProperty("expires_in", out var expires) && expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out var given) ? given : 60;
                return ((token, from, TimeSpan.FromSeconds(Math.Clamp(seconds - 30, 0, 3600))), Answer.Taken, null);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // A page instead of a token: not SHIP's answer.
        }

        return (null, Answer.No, null);
    }

    private Answer Read(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return Answer.Taken;
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            return Answer.Refused;
        }

        LogAnswer(logger, (int)response.StatusCode);
        // Anything else HomePort can't fix by asking again: not allowed, off, or a redirect.
        return response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500 ? Answer.Trouble : Answer.No;
    }

    private TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter is not { } header ? null
        : (header.Delta ?? header.Date - time.GetUtcNow()) is { } wait && wait > TimeSpan.Zero ? wait : null;

    [LoggerMessage(EventId = 792, Level = LogLevel.Debug, Message = "SHIP activity: SHIP answered {Status}")]
    private static partial void LogAnswer(ILogger logger, int status);

    [LoggerMessage(EventId = 793, Level = LogLevel.Debug, Message = "SHIP activity: SHIP couldn't be reached ({Error})")]
    private static partial void LogUnreachable(ILogger logger, string error);
}

/// <summary>Runs <see cref="ShipActivity"/>'s rounds.</summary>
internal sealed partial class ShipActivityWorker(ShipActivity activity, TimeProvider time, ILogger<ShipActivityWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var wait = ShipActivity.Interval;
            while (true)
            {
                await Task.Delay(wait, time, stoppingToken);
                var started = time.GetTimestamp();
                try
                {
                    await activity.RoundAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // A busy database, say. What was noted is still there for the next round.
                    LogFailed(logger, exception);
                }

                // A minute from start to start, and never two rounds in one.
                var left = ShipActivity.Interval - time.GetElapsedTime(started);
                wait = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // HomePort stops.
        }
    }

    [LoggerMessage(EventId = 794, Level = LogLevel.Warning, Message = "SHIP activity: a round failed; HomePort tries again in a minute")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
