using System.Data.Common;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Backups;
using HomePort.Web.Certificates;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Health;
using HomePort.Web.Hosting;
using HomePort.Web.Logbook;
using HomePort.Web.SecurityAlerts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

/// <summary>An exception out of a background service stops HomePort, so each of them logs a failed round and tries again.</summary>
public sealed class BackgroundRoundTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // What all of this is for: .NET's default, which HomePort doesn't change.
    [Fact]
    public async Task An_exception_out_of_a_background_service_stops_HomePort()
    {
        var factory = new HomePortFactory { TestServices = services => services.AddHostedService<Broken>() };
        var stopping = factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        await Task.Delay(Timeout.Infinite, stopping).WaitAsync(TimeSpan.FromSeconds(30), Ct).ContinueWith(_ => { }, TaskScheduler.Default);
        Assert.True(stopping.IsCancellationRequested);

        // Stopping throws it once more.
        await Record.ExceptionAsync(async () => await factory.DisposeAsync());
    }

    public static TheoryData<string> Failures => ["an error", "a time-out", "no memory"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Every_background_service_survives_rounds_that_fail(string failure)
    {
        var failing = new FailingReads(failure);
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:GateAccessLog", "true")],
            TestServices = services =>
            {
                services.AddSingleton<TimeProvider>(new HurriedTime());
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(failing));
            },
        };
        var services = factory.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToList();
        Assert.True(services.Count > 15);
        failing.On = true;

        // Each of these reads the database every round. Two failures: it did try again.
        var expected = new[]
        {
            typeof(CertificateHousekeeping), typeof(BackupScheduler), typeof(CredentialReminderWorker), typeof(LogbookNotifier), typeof(LogbookRetention),
            typeof(SecurityAlertWatcher), typeof(AuditRetention), typeof(AddressChanges),
        }.Select(type => type.FullName!).ToList();
        var until = DateTime.UtcNow.AddSeconds(40);
        List<string> missing;
        while ((missing = Missing()).Count > 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(100, Ct);
        }

        Assert.Empty(missing);
        // The update check is off in tests, so it ends right away.
        Assert.Empty(services.Where(service => service is not UpdateCheck && service.ExecuteTask is { IsCompleted: true }).Select(service => service.GetType().Name));
        Assert.False(factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested);

        List<string> Missing()
        {
            var warnings = factory.Logs.Entries.Where(entry => entry.Level >= LogLevel.Warning).Select(entry => entry.Category).ToList();
            return [.. expected.Where(category => warnings.Count(warning => warning == category) < 2)];
        }
    }

    [Fact]
    public async Task Stopping_ends_every_background_service_quietly()
    {
        using var factory = new HomePortFactory();
        var services = factory.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToList();
        await factory.Services.GetRequiredService<IHost>().StopAsync(Ct);

        Assert.All(services, service => Assert.True(service.ExecuteTask is null or { IsCompleted: true, IsFaulted: false }, service.GetType().Name));
        Assert.Empty(factory.Logs.Entries.Where(entry => entry.Level >= LogLevel.Error).Select(entry => $"{entry.Category}: {entry.Message}"));
    }

    [Fact]
    public async Task The_gates_access_log_goes_on_after_standard_output_failed()
    {
        var output = new FailsOnce();
        using var log = new GateAccessLog(new HomePortOptions { GateAccessLog = true }, new HurriedTime(), NullLogger<GateAccessLog>.Instance) { Output = output };
        var route = GateConfig.ToRoute(new GatedApp { Host = "app.example.com", BackendUrl = "http://192.0.2.1/" }, [], null, [], 0)!;
        await log.StartAsync(Ct);

        log.Check(new DefaultHttpContext(), route, "/first", null, [], 0);
        await output.Failed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        log.Check(new DefaultHttpContext(), route, "/second", null, [], 0);

        Assert.Contains("/second", await output.Written.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct), StringComparison.Ordinal);
        await log.StopAsync(Ct);
    }

    private sealed class Broken : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("broken");
        }
    }

    /// <summary>The real time, but nobody waits longer than a moment.</summary>
    private sealed class HurriedTime : TimeProvider
    {
        private static readonly TimeSpan Longest = TimeSpan.FromMilliseconds(50);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, Shorter(dueTime), Shorter(period));

        private static TimeSpan Shorter(TimeSpan time) => time > Longest ? Longest : time;
    }

    private sealed class FailingReads(string failure) : DbCommandInterceptor
    {
        public volatile bool On;

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
            On ? throw Failure() : result;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            On ? throw Failure() : ValueTask.FromResult(result);

        private Exception Failure() => failure switch
        {
            "an error" => new InvalidOperationException(failure),
            "a time-out" => new TaskCanceledException(failure),
            _ => new InsufficientMemoryException(failure),
        };
    }

    private sealed class FailsOnce : StringWriter
    {
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (Failed.TrySetResult())
            {
                throw new IOException("broken pipe");
            }

            Written.TrySetResult(buffer.ToString());
            return Task.CompletedTask;
        }
    }
}
