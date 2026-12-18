using System.Net;
using System.Web;
using HomePort.Data;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Sabnzbd;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Downloaders;

/// <summary>A stalled app costs each caller one request timeout at most, and only one attempt reaches it.</summary>
public sealed class DownloaderStallTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly DownloaderTestApp _app = new(Timeout);

    public void Dispose() => _app.Dispose();

    private static CancellationToken Cancel => DownloaderTestApp.Cancel;

    [Fact]
    public async Task Concurrent_loads_share_one_attempt_and_each_finishes_in_about_one_timeout()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl }, SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _app.Sabnzbd.Hold = hold;
        // Ends the hold after ten timeouts, so a load that waits for the attempt finishes (late) instead of hanging.
        using var backstop = new CancellationTokenSource(Timeout * 10);
        backstop.Token.Register(() => hold.TrySetResult());
        using var user = await _app.UserAsync();
        try
        {
            var cards = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => DownloaderTestApp.DataAsync(user, "sabnzbd")));

            // Every card gave up after its own wait, long before the held attempt could end: none waited for the attempt
            // or for another card (one after another they would take six timeouts), and none sent its own request.
            Assert.All(cards, card => Assert.Equal(HttpStatusCode.BadGateway, card.Status));
            Assert.False(backstop.IsCancellationRequested);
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
        // Ends the hold after ten timeouts, so a load that waits for the attempt finishes (late) instead of hanging.
        using var backstop = new CancellationTokenSource(Timeout * 10);
        backstop.Token.Register(() => hold.TrySetResult());
        _app.Sabnzbd.DelayWhen = request => HttpUtility.ParseQueryString(request.RequestUri!.Query)["apikey"] == "old-synthetic-key";
        using var user = await _app.UserAsync();
        try
        {
            var stalled = DownloaderTestApp.DataAsync(user, "sabnzbd");
            while (_app.Sabnzbd.Calls == 0)
            {
                await Task.Delay(10, Cancel);
            }

            await using (var scope = _app.Factory.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey, Cancel);
            }

            var fresh = await DownloaderTestApp.DataAsync(user, "sabnzbd");

            // The old attempt is held, so a load that waited for it or joined it couldn't have answered OK.
            Assert.Equal(HttpStatusCode.OK, fresh.Status);
            Assert.Equal(HttpStatusCode.BadGateway, (await stalled).Status);
            Assert.False(backstop.IsCancellationRequested);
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
