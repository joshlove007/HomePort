using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HomePort.Tests;

/// <summary>"Restart HomePort now": who may, once only, and how the waiting page tells the new process from the old one.</summary>
public sealed class AppRestartTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admins_restart_it_once_whoever_else_clicks()
    {
        using var lifetime = new Lifetime();
        var restart = new AppRestart(lifetime);
        var (first, second, coAdmin) = (await CallerAsync("restart-one", GroupLevels.Admin), await CallerAsync("restart-two", GroupLevels.Admin), await CallerAsync("restart-co", GroupLevels.CoAdmin));

        Assert.Equal(403, (await AskAsync(restart, coAdmin))!.Status);
        Assert.Equal(403, (await AskAsync(restart, first with { SessionId = "ended" }))!.Status);
        restart.Stop();
        Assert.Equal(0, lifetime.Stops);

        Assert.Null(await AskAsync(restart, first));
        Assert.Null(await AskAsync(restart, second));
        Assert.Equal(first.Id, Assert.Single(await factory.AuditAsync(AppRestart.AuditAction)).UserId);
        restart.Stop();
        await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Readiness_names_the_process_that_answers()
    {
        using var client = factory.AnonymousClient();
        using var ready = await client.GetAsync(new Uri("/healthz/ready", UriKind.Relative), Ct);
        using var other = new Lifetime();

        var instance = Assert.Single(ready.Headers.GetValues(AppRestart.InstanceHeader));
        Assert.Equal(factory.Services.GetRequiredService<AppRestart>().Instance, instance);
        Assert.NotEqual(instance, new AppRestart(other).Instance);
    }

    [Theory]
    [InlineData("KUBERNETES_SERVICE_HOST", "10.0.0.1", nameof(StartedAgainBy.Kubernetes), null)]
    [InlineData("DOTNET_RUNNING_IN_CONTAINER", "true", nameof(StartedAgainBy.Container), "docker start")]
    [InlineData("SYSTEMD_EXEC_PID", "42", nameof(StartedAgainBy.Service), "systemctl start")]
    [InlineData("SYSTEMD_EXEC_PID", "41", nameof(StartedAgainBy.Nobody), "start it yourself")]
    [InlineData("NOTHING", "", nameof(StartedAgainBy.Nobody), "start it yourself")]
    public void What_it_cant_be_sure_of_is_said_before_the_click(string variable, string value, string keeper, string? words)
    {
        var found = AppRestart.Detect(name => name == variable ? value : null, 42);

        Assert.Equal(keeper, found.ToString());
        Assert.Equal(words is null, RestartHomePort.BeforeTheClick(found) is null);
        Assert.Contains(words ?? string.Empty, RestartHomePort.BeforeTheClick(found) ?? string.Empty, StringComparison.Ordinal);
    }

    private async Task<HomePort.Web.Admin.AdminError?> AskAsync(AppRestart restart, CurrentUser caller)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await restart.AskAsync(scope.ServiceProvider, caller, null, Ct);
    }

    private async Task<CurrentUser> CallerAsync(string name, int group)
    {
        var user = await factory.AddUserAsync(name, group);
        using var client = await factory.SignedInClientAsync(user);
        return new CurrentUser(user.Id, user.Username, group, await factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct)));
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        private int _stops;

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Stops => _stops;

        public CancellationToken ApplicationStarted => _source.Token;

        public CancellationToken ApplicationStopping => _source.Token;

        public CancellationToken ApplicationStopped => _source.Token;

        public void StopApplication()
        {
            Interlocked.Increment(ref _stops);
            Stopped.TrySetResult();
        }

        public void Dispose() => _source.Dispose();
    }
}
