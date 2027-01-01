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
/// Using HomePort counts as using SHIP (the suite's contract C30, docs/suite/session-activity.md): once a minute this tells
/// SHIP which of its sessions a person used in HomePort, so SHIP doesn't sign them out for being idle. Only what a person
/// did is noted (<see cref="ShipActivityEndpoints"/>), and noting never waits. Who may be named is looked up as it's sent: a
/// session that ended or is behind the lock screen, one from another way in and one from before the connection to SHIP
/// changed (<see cref="OidcConnection"/>) is left out. Nothing of it is saved.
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

    // The browser says how old a click is in whole seconds, and its report takes a moment to arrive.
    private static readonly TimeSpan Inexact = TimeSpan.FromSeconds(1);

    // When a click was noted, measured like the waits below, how long ago it already was then, and how much longer it may have been.
    private readonly record struct Used(long Noted, TimeSpan Ago, TimeSpan Inexact);

    private readonly ConcurrentDictionary<string, Used> _notes = new(StringComparer.Ordinal);

    // When each session left the lock screen; null while it's being unlocked. From before this start nobody knows, so then
    // the start counts as it.
    private readonly ConcurrentDictionary<string, long?> _unlocked = new(StringComparer.Ordinal);
    private readonly long _started = time.GetTimestamp();

    // Only one round at a time touches these. Waits are measured, not read off the clock: somebody may set that back.
    private readonly SemaphoreSlim _round = new(1, 1);
    private (ShipFeedTarget? Target, DateTime? Since) _connection;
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

        /// <summary>Not asked: nobody is left to name.</summary>
        Nobody,

        /// <summary>Not asked: the connection changed, and the next round has the new one.</summary>
        Changed,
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

    /// <summary>Notes that a person used this HomePort session <paramref name="ago"/>, as their browser says. Never waits.</summary>
    public void Note(string sessionId, TimeSpan ago) => Note(sessionId, ago, Inexact);

    /// <summary>The same for a page somebody opens right now: HomePort sees that itself.</summary>
    public void NoteNow(string sessionId) => Note(sessionId, TimeSpan.Zero, TimeSpan.Zero);

    private void Note(string sessionId, TimeSpan ago, TimeSpan inexact)
    {
        if (ago < TimeSpan.Zero || ago >= MaxAge || (_notes.Count >= MaxNotes && !_notes.ContainsKey(sessionId)))
        {
            return;
        }

        var used = new Used(time.GetTimestamp(), ago, inexact);
        _notes.AddOrUpdate(sessionId, used, (_, noted) => AgeOf(noted) < AgeOf(used) ? noted : used);
    }

    /// <summary>
    /// Runs <paramref name="unlock"/>, which takes this session off the lock screen. Nothing done before that counts, also
    /// when the browser only reports it afterwards: nothing done on the lock screen may (C30 §4), and unlocking doesn't either.
    /// </summary>
    public async Task<bool> UnlockAsync(string sessionId, Func<Task<bool>> unlock)
    {
        _unlocked[sessionId] = null;
        try
        {
            return await unlock();
        }
        finally
        {
            _unlocked[sessionId] = time.GetTimestamp();
        }
    }

    private bool IsFromBeforeUnlock(string sessionId, Used used) =>
        (_unlocked.TryGetValue(sessionId, out var at) && at is null) || IsFromBefore(used, time.GetElapsedTime(at ?? _started));

    // Whether it may be from before something that was this long ago: the unlock, or the start of the session.
    private bool IsFromBefore(Used used, TimeSpan ago) => AgeOf(used) + used.Inexact > ago;

    private TimeSpan AgeOf(Used used) => time.GetElapsedTime(used.Noted) + used.Ago;

    /// <summary>One round: tells SHIP about everything noted since the last, or keeps it while SHIP asked for time.</summary>
    internal async Task RoundAsync(CancellationToken cancellationToken)
    {
        await _round.WaitAsync(cancellationToken);
        try
        {
            foreach (var note in _notes.Where(note => AgeOf(note.Value) >= MaxAge))
            {
                _notes.TryRemove(note);
            }

            // By now anything from before is too old anyway.
            foreach (var entry in _unlocked.Where(entry => entry.Value is { } at && time.GetElapsedTime(at) >= MaxAge + Inexact))
            {
                _unlocked.TryRemove(entry);
            }

            // Also with nothing to send: a change of the connection has to be seen soon, for the page.
            await using var scope = scopes.CreateAsyncScope();
            var connection = await ConnectionAsync(scope.ServiceProvider, cancellationToken);
            if (connection != _connection)
            {
                // Another connection, or the same one after another: what the last one said no longer counts.
                (_connection, _token, _wait, _troubles) = (connection, null, null, 0);
                _state = (int)ShipActivityState.NotTried;
            }

            if (connection.Target is null)
            {
                _notes.Clear();
                return;
            }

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
                if (!await SendAsync(scope.ServiceProvider, chunk, cancellationToken))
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

    /// <summary>SHIP, if it can be told anything, and since when it has this address and client here (<see cref="OidcConnection"/>). Without that time nobody can be named.</summary>
    private static async Task<(ShipFeedTarget? Target, DateTime? Since)> ConnectionAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // The time first: with a change in between it's the older one, and the look before sending finds another.
        var before = await OidcConfig.LoadAsync(services.GetRequiredService<SettingsStore>(), cancellationToken);
        var (target, _) = await ShipFeedTarget.FindAsync(services, cancellationToken);
        return target is not null && before.IsUsable(target.ProviderId) ? (target, before.GetProvider(target.ProviderId).ConnectionChanged) : default;
    }

    // False once SHIP doesn't want more for now. What wasn't sent stays noted.
    private async Task<bool> SendAsync(IServiceProvider services, KeyValuePair<string, Used>[] notes, CancellationToken cancellationToken)
    {
        // Looked up before asking for a token, which nobody may need, and again right before each call: a token takes time.
        var (sent, answer) = await NameAsync(services, notes, cancellationToken);
        TimeSpan? retryAfter = null;
        if (answer is null)
        {
            (sent, answer, retryAfter) = await TellAsync(services, sent, cancellationToken);
        }

        switch (answer)
        {
            case Answer.Nobody:
                return true;
            case Answer.Changed:
                return false;
            case Answer.Taken:
                (_wait, _troubles) = (null, 0);
                _state = (int)ShipActivityState.On;
                foreach (var (note, _) in sent)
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

    // Whom SHIP may hear about now, with the sid each has now: confirming it's you or a re-check at SHIP may have given the
    // session a newer one. Nor does a click from before the sign-in count, which another tab may only report now: it can be
    // from the lock screen, or somebody else's. Forgets the others. An answer when there's nothing to ask.
    private async Task<(List<(KeyValuePair<string, Used> Note, string Sid)> Named, Answer? Instead)> NameAsync(
        IServiceProvider services, IReadOnlyCollection<KeyValuePair<string, Used>> notes, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var upTo = now + ClockAhead.Slack;
        var (target, since) = _connection;
        var ids = notes.Select(note => note.Key).ToList();
        var method = OidcSessionInfo.MethodFor(target!.ProviderId);
        // By the same rules as Sessions.FindActiveAsync, and only from this connection.
        var sids = await services.GetRequiredService<HomePortDb>().Sessions.AsNoTracking()
            .Where(s => ids.Contains(s.Id) && s.Method == method && s.Created > since && s.Created <= upTo && s.ProviderSid != null && !s.Revoked && !s.ScreenLocked && s.Expires > now && !s.User!.Locked && !s.User.Disabled)
            .ToDictionaryAsync(s => s.Id, s => (Sid: s.ProviderSid!, s.Created), cancellationToken);
        // Changed since the round began: these may be the new connection's, and this target is the old one. The next round has both right.
        if (await ConnectionAsync(services, cancellationToken) != _connection)
        {
            return ([], Answer.Changed);
        }

        var named = new List<(KeyValuePair<string, Used>, string)>();
        foreach (var note in notes)
        {
            if (AgeOf(note.Value) < MaxAge && !IsFromBeforeUnlock(note.Key, note.Value) && sids.TryGetValue(note.Key, out var session) &&
                !IsFromBefore(note.Value, time.GetUtcNow().UtcDateTime - session.Created) && OidcSessionInfo.IsRawSid(session.Sid))
            {
                named.Add((note, session.Sid));
            }
            else
            {
                _notes.TryRemove(note);
            }
        }

        return (named, named.Count == 0 ? Answer.Nobody : null);
    }

    private byte[] Body(List<(KeyValuePair<string, Used> Note, string Sid)> named)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            sessions = named.GroupBy(one => one.Sid, StringComparer.Ordinal).Select(same => new { sid = same.Key, at = now - same.Min(one => AgeOf(one.Note.Value)) }),
        });
    }

    private async Task<(List<(KeyValuePair<string, Used> Note, string Sid)> Named, Answer Answer, TimeSpan? RetryAfter)> TellAsync(
        IServiceProvider services, List<(KeyValuePair<string, Used> Note, string Sid)> named, CancellationToken cancellationToken)
    {
        var target = _connection.Target!;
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
                        return (named, answer, later);
                    }

                    _token = token = given.Value;
                }

                (named, var instead) = await NameAsync(services, [.. named.Select(one => one.Note)], cancellationToken);
                if (instead is { } nothing)
                {
                    return (named, nothing, null);
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target.Issuer + Path)) { Content = new ByteArrayContent(Body(named)) };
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
                    return (named, said, RetryAfter(response));
                }

                _token = null;
                if (again)
                {
                    LogAnswer(logger, (int)response.StatusCode);
                    return (named, Answer.Trouble, RetryAfter(response));
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // The type only: a message could name the address, never more.
            var error = exception.GetType().Name;
            LogUnreachable(logger, error);
            return (named, Answer.Trouble, null);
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
                // Dropped half a minute before its end, or halfway for a short one, which then still does for its round.
                seconds = Math.Clamp(seconds, 0, 3600);
                return ((token, from, TimeSpan.FromSeconds(Math.Max(seconds - 30, seconds / 2.0))), Answer.Taken, null);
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
