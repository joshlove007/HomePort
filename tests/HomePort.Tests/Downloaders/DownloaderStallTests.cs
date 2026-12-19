using System.Net;
using System.Web;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Sabnzbd;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HomePort.Tests.Downloaders;

/// <summary>A stalled app costs each caller one wait of its own at most, and only one attempt reaches it.</summary>
public sealed class DownloaderStallTests : IDisposable
{
    // The callers' waits run on timers only the test fires, and the request timeout is far away, so nothing here depends
    // on how fast a busy machine is: the held attempt can only end when the test lets it.
    private readonly ManualTimers _waits = new();
    private readonly DownloaderTestApp _app;

    public DownloaderStallTests() =>
        _app = new(TimeSpan.FromMinutes(2), services => services.AddSingleton(provider =>
            new DownloaderSessions(_waits, provider.GetRequiredService<IOptions<IntegrationHttpOptions>>())));

    public void Dispose() => _app.Dispose();

    private static CancellationToken Cancel => DownloaderTestApp.Cancel;

    [Fact]
    public async Task Concurrent_loads_share_one_attempt_and_each_finishes_after_its_own_wait()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl }, SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.Sabnzbd.Hold = hold;
        using var user = await _app.UserAsync();
        try
        {
            var loads = Enumerable.Range(0, 6).Select(_ => DownloaderTestApp.DataAsync(user, "sabnzbd")).ToList();

            // All six wait at once on the one held attempt: one after another, only one wait would exist at a time (the
            // guard only turns that into a failure instead of a hang).
            await _app.Sabnzbd.Held.WaitAsync(Cancel);
            await _waits.WaitForTimersAsync(6, Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel);
            Assert.DoesNotContain(loads, load => load.IsCompleted);
            _waits.FireAll();

            // Each finishes within that one wait window: a caller that went on to wait again would start a timer the
            // test never fires instead of finishing.
            var all = Task.WhenAll(loads);
            Assert.Same(all, await Task.WhenAny(all, _waits.WaitForTimersAsync(7, Cancel)));
            var cards = await all;

            // Every card gave up after its own wait while the attempt was still held: none waited for the attempt or for
            // another card, and none sent its own request.
            Assert.All(cards, card => Assert.Equal(HttpStatusCode.BadGateway, card.Status));
            Assert.False(hold.Task.IsCompleted);
            Assert.Equal(1, _app.Sabnzbd.Calls);
        }
        finally
        {
            hold.TrySetResult();
        }
    }

    [Fact]
    public async Task New_settings_dont_wait_behind_an_attempt_with_the_old_ones()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl }, SabnzbdSettings.ApiKeySecret, "old-synthetic-key");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.Sabnzbd.Hold = hold;
        _app.Sabnzbd.DelayWhen = request => HttpUtility.ParseQueryString(request.RequestUri!.Query)["apikey"] == "old-synthetic-key";
        using var user = await _app.UserAsync();
        try
        {
            var stalled = DownloaderTestApp.DataAsync(user, "sabnzbd");
            await _app.Sabnzbd.Held.WaitAsync(Cancel);
            await _waits.WaitForTimersAsync(1, Cancel).WaitAsync(TimeSpan.FromMinutes(2), Cancel);

            await using (var scope = _app.Factory.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey, Cancel);
            }

            // No wait ends before this answers, so a load that waited for the held attempt or joined it would never
            // answer (the guard only stops a hang).
            var fresh = await DownloaderTestApp.DataAsync(user, "sabnzbd").WaitAsync(TimeSpan.FromMinutes(2), Cancel);
            _waits.FireAll();

            Assert.Equal(HttpStatusCode.OK, fresh.Status);
            Assert.Equal(HttpStatusCode.BadGateway, (await stalled).Status);
            Assert.False(hold.Task.IsCompleted);
        }
        finally
        {
            hold.TrySetResult();
        }
    }

    [Fact]
    public async Task A_caller_giving_up_doesnt_cancel_the_attempt_the_others_wait_for()
    {
        var sessions = new DownloaderSessions(TimeProvider.System);
        var answer = new TaskCompletionSource<DownloaderSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var tokens = new List<CancellationToken>();
        Task<DownloaderSnapshot> Attempt(CancellationToken token)
        {
            Interlocked.Increment(ref attempts);
            lock (tokens)
            {
                tokens.Add(token);
            }

            return answer.Task;
        }

        using var leaving = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var first = sessions.GuardAsync("app", "key", Attempt, leaving.Token);
        var second = sessions.GuardAsync("app", "key", Attempt, Cancel);
        await leaving.CancelAsync();
        answer.SetResult(new DownloaderSnapshot(DownloaderOutcome.Ok, []));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(DownloaderOutcome.Ok, (await second).Outcome);
        Assert.Equal(1, attempts);
        Assert.Equal([CancellationToken.None], tokens);
    }
}
