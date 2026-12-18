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
    }

    private static Task<HttpResponseMessage> GetAdminAsync(HttpClient client) =>
        client.GetAsync(new Uri("/admin", UriKind.Relative), TestContext.Current.CancellationToken);

    private static async Task AssertSentToSignInAsync(HttpClient client)
    {
        using var response = await GetAdminAsync(client);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/signin", response.Headers.Location!.PathAndQuery, StringComparison.Ordinal);
    }
}
