using System.Diagnostics;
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
        _app.Sabnzbd.Delay = TimeSpan.FromSeconds(30);
        using var user = await _app.UserAsync();
        var clock = Stopwatch.StartNew();

        var cards = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => DownloaderTestApp.DataAsync(user, "sabnzbd")));

        Assert.All(cards, card => Assert.Equal(HttpStatusCode.BadGateway, card.Status));
        // One after another they would take six timeouts.
        Assert.True(clock.Elapsed < Timeout * 2, $"took {clock.Elapsed}");
        Assert.Equal(1, _app.Sabnzbd.Calls);
    }

    [Fact]
    public async Task New_settings_dont_wait_behind_an_attempt_with_the_old_ones()
    {
        await _app.SetUpAsync("sabnzbd", new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl }, SabnzbdSettings.ApiKeySecret, "old-synthetic-key");
        _app.Sabnzbd.Delay = TimeSpan.FromSeconds(30);
        _app.Sabnzbd.DelayWhen = request => HttpUtility.ParseQueryString(request.RequestUri!.Query)["apikey"] == "old-synthetic-key";
        using var user = await _app.UserAsync();

        var stalled = DownloaderTestApp.DataAsync(user, "sabnzbd");
        while (_app.Sabnzbd.Calls == 0)
        {
            await Task.Delay(10, Cancel);
        }

        await using (var scope = _app.Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(SabnzbdSettings.ApiKeySecret, FakeSabnzbd.ApiKey, Cancel);
        }

        var clock = Stopwatch.StartNew();
        var fresh = await DownloaderTestApp.DataAsync(user, "sabnzbd");

        Assert.Equal(HttpStatusCode.OK, fresh.Status);
        Assert.True(clock.Elapsed < Timeout / 2, $"took {clock.Elapsed}");
        Assert.Equal(HttpStatusCode.BadGateway, (await stalled).Status);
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
