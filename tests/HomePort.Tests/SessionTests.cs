using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

public sealed class SessionTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public SessionTests(HomePortFactory factory) => _factory = factory;

    [Fact]
    public async Task A_valid_admin_session_opens_the_admin_page()
    {
        var admin = await _factory.AddUserAsync("admin-ok", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(admin);

        using var response = await GetAdminAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_revoked_session_is_rejected()
    {
        var admin = await _factory.AddUserAsync("admin-revoked", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(admin);

        await _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true)));

        await AssertSentToSignInAsync(client);
    }

    [Fact]
    public async Task An_expired_session_is_rejected()
    {
        var admin = await _factory.AddUserAsync("admin-expired", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(admin);

        await _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == admin.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Expires, DateTime.UtcNow.AddMinutes(-1))));

        await AssertSentToSignInAsync(client);
    }

    [Fact]
    public async Task Disabling_or_locking_the_user_ends_the_session()
    {
        var disabled = await _factory.AddUserAsync("admin-disabled", GroupLevels.Admin);
        var locked = await _factory.AddUserAsync("admin-locked", GroupLevels.Admin);
        using var disabledClient = await _factory.SignedInClientAsync(disabled);
        using var lockedClient = await _factory.SignedInClientAsync(locked);

        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == disabled.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, true)));
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == locked.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Locked, true)));

        await AssertSentToSignInAsync(disabledClient);
        await AssertSentToSignInAsync(lockedClient);
    }

    [Fact]
    public async Task A_group_change_applies_to_the_next_request()
    {
        var user = await _factory.AddUserAsync("demoted", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(user);
        using (var before = await GetAdminAsync(client))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User)));

        using var after = await GetAdminAsync(client);
        Assert.Equal(HttpStatusCode.Forbidden, after.StatusCode);
    }

    [Fact]
    public async Task Sessions_record_who_signed_in()
    {
        var user = await _factory.AddUserAsync("recorded", GroupLevels.User);
        using var client = await _factory.SignedInClientAsync(user);

        await _factory.UpdateAsync(async db =>
        {
            var session = await db.Sessions.SingleAsync(s => s.UserId == user.Id, TestContext.Current.CancellationToken);
            Assert.False(session.Revoked);
            Assert.True(session.Expires > DateTime.UtcNow);
            Assert.Equal(DateTimeKind.Utc, session.Created.Kind);
            Assert.True(session.Id.Length >= 40);
        });
    }

    [Fact]
    public async Task Open_admin_pages_are_signed_out_after_revocation_or_a_group_change()
    {
        var user = await _factory.AddUserAsync("circuit-user", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(user);
        var sessionId = string.Empty;
        await _factory.UpdateAsync(async db => sessionId = (await db.Sessions.SingleAsync(s => s.UserId == user.Id, TestContext.Current.CancellationToken)).Id);
        var principal = Sessions.CreatePrincipal(user.Id, user.Username, GroupLevels.Admin, sessionId);
        var revalidation = new SessionRevalidation(NullLoggerFactory.Instance, _factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        Assert.True(await revalidation.IsStillValidAsync(principal, TestContext.Current.CancellationToken));

        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.GroupId, GroupLevels.User)));
        Assert.False(await revalidation.IsStillValidAsync(principal, TestContext.Current.CancellationToken));

        Assert.False(await revalidation.IsStillValidAsync(Sessions.CreatePrincipal(user.Id, user.Username, GroupLevels.Admin, "unknown-session"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Working_on_an_open_admin_page_keeps_last_seen_current()
    {
        var ct = TestContext.Current.CancellationToken;
        var user = await _factory.AddUserAsync("circuit-seen", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(user);
        var stale = DateTime.UtcNow.AddMinutes(-10);
        Task MakeStaleAsync() => _factory.UpdateAsync(db => db.Sessions.Where(s => s.UserId == user.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeen, stale), ct));
        async Task<DateTime> LastSeenAsync()
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<HomePortDb>().Sessions.Where(s => s.UserId == user.Id).Select(s => s.LastSeen).SingleAsync(ct);
        }

        await MakeStaleAsync();
        string sessionId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            sessionId = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(ct);
        }

        var touches = _factory.Services.GetRequiredService<SessionTouches>();
        var revalidation = new SessionRevalidation(NullLoggerFactory.Instance, _factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        Assert.True(await revalidation.IsStillValidAsync(Sessions.CreatePrincipal(user.Id, user.Username, GroupLevels.Admin, sessionId), ct));
        await touches.FlushAsync(ct);
        Assert.True(await LastSeenAsync() > stale.AddMinutes(5));

        await MakeStaleAsync();
        var caller = new CurrentUser(user.Id, user.Username, GroupLevels.Admin, sessionId);
        Assert.Null(await HomePort.Web.Components.Admin.AdminPage.RunAsCallerAsync(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(), caller, TimeProvider.System, (_, _) => Task.FromResult<HomePort.Web.Admin.AdminError?>(null)));
        await touches.FlushAsync(ct);

        Assert.True(await LastSeenAsync() > stale.AddMinutes(5));

        // A time from a clock that ran ahead doesn't stay either.
        stale = DateTime.UtcNow.AddDays(40);
        await MakeStaleAsync();
        Assert.True(await revalidation.IsStillValidAsync(Sessions.CreatePrincipal(user.Id, user.Username, GroupLevels.Admin, sessionId), ct));
        await touches.FlushAsync(ct);
        Assert.InRange(await LastSeenAsync(), DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
    }

    private static Task<HttpResponseMessage> GetAdminAsync(HttpClient client) =>
        client.GetAsync(new Uri("/admin", UriKind.Relative), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Touches_noted_before_the_service_is_disposed_are_written_by_its_final_flush()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new HomePortFactory();
        var user = await factory.AddUserAsync("touch-shutdown", GroupLevels.User);
        var now = DateTime.UtcNow;
        var stale = now.AddMinutes(-10);
        string[] ids = ["shutdown-a", "shutdown-b"];
        await factory.UpdateAsync(async db =>
        {
            db.Sessions.AddRange(ids.Select(id => new Session { Id = id, UserId = user.Id, Created = stale, LastSeen = stale, Expires = now.AddDays(1) }));
            await db.SaveChangesAsync(ct);
        });
        // The hosted instance, running its loop.
        var touches = factory.Services.GetRequiredService<SessionTouches>();
        foreach (var id in ids)
        {
            touches.Touch(id, stale, now);
        }

        // Disposed while the worker may still be running (a host that gave up waiting for it): the worker then stops
        // and its final flush must still be able to write.
        touches.Dispose();
        await touches.ExecuteTask!.WaitAsync(TimeSpan.FromMinutes(2), ct);

        var seen = await factory.QueryAsync(db => db.Sessions.Where(s => ids.Contains(s.Id)).Select(s => s.LastSeen).ToListAsync(ct));
        Assert.Equal(ids.Length, seen.Count);
        Assert.All(seen, lastSeen => Assert.True(lastSeen > stale.AddMinutes(5)));
    }

    [Fact]
    public async Task A_flush_cancelled_mid_batch_leaves_the_rest_for_the_next_flush()
    {
        var ct = TestContext.Current.CancellationToken;
        var updates = new CancelAfterFirstUpdate();
        using var factory = new HomePortFactory { ConfigureServices = services => services.ConfigureDbContext<HomePortDb>(o => o.AddInterceptors(updates)) };
        var user = await factory.AddUserAsync("touch-cancel", GroupLevels.User);
        var now = DateTime.UtcNow;
        var stale = now.AddMinutes(-10);
        string[] ids = ["touch-a", "touch-b", "touch-c"];
        await factory.UpdateAsync(async db =>
        {
            db.Sessions.AddRange(ids.Select(id => new Session { Id = id, UserId = user.Id, Created = stale, LastSeen = stale, Expires = now.AddDays(1) }));
            await db.SaveChangesAsync(ct);
        });
        // Its own instance, not the hosted one, so no background flush takes the notes meanwhile.
        using var touches = new SessionTouches(factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<SessionTouches>.Instance);
        foreach (var id in ids)
        {
            touches.Touch(id, stale, now);
        }

        // HomePort stopping after the first session was written.
        using var stopping = new CancellationTokenSource();
        updates.Stopping = stopping;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => touches.FlushAsync(stopping.Token));
        updates.Stopping = null;
        var rest = await touches.FlushAsync(CancellationToken.None);

        Assert.Equal(ids.Length - 1, rest);
        var seen = await factory.QueryAsync(db => db.Sessions.Where(s => ids.Contains(s.Id)).Select(s => s.LastSeen).ToListAsync(ct));
        Assert.All(seen, lastSeen => Assert.True(lastSeen > stale.AddMinutes(5)));
    }

    /// <summary>Cancels <see cref="Stopping"/> once an UPDATE has run, as a shutdown in the middle of a flush would.</summary>
    private sealed class CancelAfterFirstUpdate : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public CancellationTokenSource? Stopping { get; set; }

        public override ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal))
            {
                Stopping?.Cancel();
            }

            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task A_flush_waits_for_the_one_already_writing()
    {
        var ct = TestContext.Current.CancellationToken;
        var updates = new HoldFirstSessionUpdate();
        using var factory = new HomePortFactory { ConfigureServices = services => services.ConfigureDbContext<HomePortDb>(o => o.AddInterceptors(updates)) };
        var user = await factory.AddUserAsync("touch-wait", GroupLevels.User);
        var now = DateTime.UtcNow;
        var stale = now.AddMinutes(-10);
        string[] ids = ["wait-a", "wait-b"];
        await factory.UpdateAsync(async db =>
        {
            db.Sessions.AddRange(ids.Select(id => new Session { Id = id, UserId = user.Id, Created = stale, LastSeen = stale, Expires = now.AddDays(1) }));
            await db.SaveChangesAsync(ct);
        });
        // Its own instance, not the hosted one, so no background flush runs in between.
        using var touches = new SessionTouches(factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, NullLogger<SessionTouches>.Instance);

        touches.Touch("wait-a", stale, now);
        var first = touches.FlushAsync(ct);
        try
        {
            // The first flush has taken its batch and is about to write it (or failed before it got there): one of the two
            // always happens, so this needs no time limit.
            await Task.WhenAny(updates.Holding.Task, first).WaitAsync(ct);
            if (!updates.Holding.Task.IsCompleted)
            {
                await first;
                Assert.Fail("The first flush finished without reaching the held update.");
            }

            touches.Touch("wait-b", stale, now);
            var second = touches.FlushAsync(ct);

            // Waiting for the first, so it hasn't taken (let alone written) the new note.
            Assert.False(second.IsCompleted);
            Assert.Equal(["wait-a"], updates.Started);

            updates.Release.SetResult();
            Assert.Equal(1, await first);
            Assert.Equal(1, await second);
            Assert.Equal(["wait-a", "wait-b"], updates.Started);
        }
        finally
        {
            // Never leave the first flush blocked when an assertion failed.
            updates.Release.TrySetResult();
        }
    }

    /// <summary>Holds the first UPDATE of a session until <see cref="Release"/>, and records which sessions were updated, in order.</summary>
    private sealed class HoldFirstSessionUpdate : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _held;

        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public System.Collections.Concurrent.ConcurrentQueue<string> Started { get; } = new();

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var session = command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
                ? command.Parameters.Cast<System.Data.Common.DbParameter>().Select(p => p.Value as string).FirstOrDefault(v => v?.StartsWith("wait-", StringComparison.Ordinal) == true)
                : null;
            if (session is not null)
            {
                Started.Enqueue(session);
                if (Interlocked.Exchange(ref _held, 1) == 0)
                {
                    Holding.SetResult();
                    await Release.Task.WaitAsync(cancellationToken);
                }
            }

            return result;
        }
    }

    private static async Task AssertSentToSignInAsync(HttpClient client)
    {
        using var response = await GetAdminAsync(client);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/signin", response.Headers.Location!.PathAndQuery, StringComparison.Ordinal);
    }
}
