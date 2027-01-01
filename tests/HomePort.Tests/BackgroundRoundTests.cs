using System.Data.Common;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Backups;
using HomePort.Web.Certificates;
using HomePort.Web.Compat;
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
        // It only breaks once the test has what it needs: a host that has stopped may be gone before it's asked for anything.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new HomePortFactory { TestServices = services => services.AddHostedService(_ => new Broken(ready.Task)) };
        var stopping = factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        Assert.False(stopping.IsCancellationRequested);
        ready.SetResult();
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
    public async Task A_backup_that_cant_be_noted_is_made_once_and_costs_no_older_one()
    {
        var failing = new FailingReads("an error") { Only = "INSERT INTO \"AuditLog\"" };
        using var factory = new HomePortFactory
        {
            TestServices = services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(failing)),
        };
        await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(
            BackupSettings.Section, new BackupSettings { Schedule = BackupSettings.Daily, KeepLast = 14 }, Ct));
        var folder = await factory.QueryAsync(db => Task.FromResult(Directory.CreateDirectory(DatabaseBackups.Folder(db)).FullName));
        var older = Enumerable.Range(1, 14).Select(day => $"homeport-{DateTime.UtcNow.AddDays(-day):yyyyMMddHHmmss}.db").ToList();
        foreach (var path in older.Select(name => Path.Combine(folder, name)))
        {
            await File.WriteAllTextAsync(path, "", Ct);
            new BackupNote(BackupNote.Scheduled, null, null).Save(path);
        }

        failing.On = true;
        for (var tick = 0; tick < 14; tick++)
        {
            await Assert.ThrowsAnyAsync<Exception>(RoundAsync);
        }

        var made = Assert.Single(Backups().Except(older));
        Assert.Empty(older.Except(Backups()));

        // After a restart the file itself says so.
        var unnoted = factory.Services.GetRequiredService<UnnotedBackups>().Made;
        var remembered = unnoted.ToList();
        unnoted.Clear();
        Assert.Null(await RoundAsync());

        // Without a restart it's remembered, also when the file doesn't say what it is.
        unnoted.AddRange(remembered);
        File.Delete(BackupNote.PathFor(Path.Combine(folder, made)));
        await Assert.ThrowsAnyAsync<Exception>(RoundAsync);
        Assert.Equal(15, Backups().Count);

        // Noted once that works again, and only then the oldest one goes.
        failing.On = false;
        Assert.Null(await RoundAsync());
        Assert.Null(await RoundAsync());
        Assert.Equal([.. older.SkipLast(1).Append(made).Order(StringComparer.Ordinal)], Backups());
        Assert.Single(await factory.AuditAsync("database.backup"), entry => entry.Detail == $"Backup {made} (scheduled)");
        Assert.Single(await factory.AuditAsync("database.backup.prune"));

        async Task<string?> RoundAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await BackupScheduler.RunDueAsync(scope.ServiceProvider, Ct);
        }

        List<string> Backups() => [.. Directory.GetFiles(folder, "homeport-*.db").Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task An_alert_is_finished_after_memory_ran_out()
    {
        var failing = new FailingReads("no memory");
        using var factory = new HomePortFactory
        {
            TestServices = services =>
            {
                services.AddSingleton<TimeProvider>(new HurriedTime());
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(failing));
            },
        };
        var sender = factory.Services.GetRequiredService<SecurityAlertSender>();
        failing.On = true;
        var alert = new SecurityAlert(SecurityEvent.ProtectionOff, "Memory check", "Synthetic", DateTime.UtcNow, "memory-check");
        Assert.True(sender.TryQueue(alert));
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!factory.Logs.Entries.Any(entry => entry.Category == typeof(SecurityAlertSender).FullName && entry.Level >= LogLevel.Warning))
        {
            Assert.True(DateTime.UtcNow < until, "The failed try isn't in the log.");
            await Task.Delay(50, Ct);
        }

        Assert.Contains(sender.Pending(), pending => pending.Id == alert.Id);
        failing.On = false;
        await sender.FinishedAsync(alert.Id).WaitAsync(TimeSpan.FromSeconds(30), Ct);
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

    private sealed class Broken(Task ready) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await ready.WaitAsync(stoppingToken);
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

    internal sealed class FailingReads(string failure) : DbCommandInterceptor
    {
        public volatile bool On;

        /// <summary>Only commands with this in their text or as a parameter; empty for all.</summary>
        public string Only { get; init; } = "";

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
            Fails(command) ? throw Failure() : result;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
            Fails(command) ? throw Failure() : ValueTask.FromResult(result);

        private bool Fails(DbCommand command) => On &&
            (command.CommandText.Contains(Only, StringComparison.Ordinal) || command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value as string == Only));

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
