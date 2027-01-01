using System.Net;
using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Oidc;

/// <summary>A session that started while the server's clock ran ahead ends once the clock is put right.</summary>
public sealed class SessionClockTests : IDisposable
{
    private static readonly Uri Page = new("/account/security", UriKind.Relative);

    private readonly OidcTestApp _test = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateTime Now => _test.Time.GetUtcNow().UtcDateTime;

    public void Dispose() => _test.Dispose();

    [Theory]
    [InlineData(-30)]
    [InlineData(4)]
    public async Task A_small_difference_or_an_older_session_signs_nobody_out(int minutesAhead)
    {
        var user = await _test.AddUserAsync("alice", GroupLevels.User);
        _test.Time.ClockSet = TimeSpan.FromMinutes(minutesAhead);
        using var client = await _test.SignedInClientAsync(user);

        _test.Time.ClockSet = TimeSpan.Zero;

        Assert.Equal(HttpStatusCode.OK, await OpenAsync(client));
        Assert.Equal(0, await _test.WithDbAsync(db => Sessions.EndAheadAsync(db, Now, Ct)));
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(client));
    }

    [Fact]
    public async Task One_from_ahead_ends_and_the_person_signs_in_again_right_away()
    {
        var user = await _test.AddUserAsync("alice", GroupLevels.User);
        _test.Time.ClockSet = TimeSpan.FromHours(1);
        using var client = await _test.SignedInClientAsync(user);
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(client));

        _test.Time.ClockSet = TimeSpan.Zero;
        Assert.Equal(HttpStatusCode.Redirect, await OpenAsync(client));

        using var again = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        again.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(client));
        await _test.WithDbAsync(db => Sessions.EndAheadAsync(db, Now, Ct));
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(client));
    }

    [Theory]
    [InlineData("own", false)]
    [InlineData("own", true)]
    [InlineData(OrganizrImport.ImportedSessionPrefix + "1", false)]
    public async Task Every_kind_ends_and_stays_ended_when_the_clock_catches_up(string id, bool screenLocked)
    {
        var user = await _test.AddUserAsync("alice", GroupLevels.User);
        var now = Now;
        await _test.WithDbAsync(db =>
        {
            db.Sessions.AddRange(
                new Session { Id = id, UserId = user.Id, Created = now.AddHours(1), LastSeen = now.AddHours(1), Expires = now.AddDays(2), ScreenLocked = screenLocked },
                new Session { Id = "ordinary", UserId = user.Id, Created = now, LastSeen = now, Expires = now.AddDays(2) });
            return db.SaveChangesAsync(Ct);
        });

        Assert.Equal(default, await _test.WithDbAsync(db => Sessions.ReadAsync(db, id, now, Ct)));
        Assert.Equal(["ordinary"], (await _test.WithDbAsync(db => Sessions.FindActiveAsync(db, [id, "ordinary"], now, Ct))).Keys);

        Assert.InRange(await _test.WithDbAsync(db => Sessions.EndAheadAsync(db, now, Ct)), 0, 1);
        Assert.Equal([id], await _test.WithDbAsync(db => db.Sessions.Where(s => s.Revoked).Select(s => s.Id).ToListAsync(Ct)));
        Assert.Equal(default, await _test.WithDbAsync(db => Sessions.ReadAsync(db, id, now.AddHours(2), Ct)));
        Assert.NotNull((await _test.WithDbAsync(db => Sessions.ReadAsync(db, "ordinary", now.AddHours(2), Ct))).Active);
    }

    [Theory]
    [InlineData("one", false)]
    [InlineData("one", true)]
    [InlineData("many", false)]
    [InlineData("many", true)]
    [InlineData("one while it can't be saved", false)]
    [InlineData("many while it can't be saved", false)]
    public async Task Once_refused_it_stays_refused_however_late_the_clean_up_is(string read, bool screenLocked)
    {
        var user = await _test.AddUserAsync("alice", GroupLevels.User);
        var now = Now;
        var id = Guid.NewGuid().ToString("N");
        await _test.WithDbAsync(db =>
        {
            db.Sessions.AddRange(
                new Session { Id = id, UserId = user.Id, Created = now.AddMinutes(6), LastSeen = now.AddMinutes(6), Expires = now.AddDays(2), ScreenLocked = screenLocked },
                new Session { Id = "ordinary", UserId = user.Id, Created = now.AddMinutes(4), LastSeen = now, Expires = now.AddDays(2) });
            return db.SaveChangesAsync(Ct);
        });
        var unsaved = read.Contains("saved", StringComparison.Ordinal);

        await _test.WithDbAsync(async db =>
        {
            // What reads it may be refused and rolled back itself.
            await using var transaction = unsaved ? await db.Database.BeginTransactionAsync(Ct) : null;
            if (read.StartsWith("one", StringComparison.Ordinal))
            {
                Assert.Equal(default, await Sessions.ReadAsync(db, id, now, Ct));
                Assert.NotNull((await Sessions.ReadAsync(db, "ordinary", now, Ct)).Active);
            }
            else
            {
                Assert.Equal(["ordinary"], (await Sessions.FindActiveAsync(db, [id, "ordinary"], now, Ct)).Keys);
            }

            return 0;
        });

        var saved = await _test.WithDbAsync(db => db.Sessions.Where(s => s.Revoked).Select(s => s.Id).ToListAsync(Ct));
        Assert.Equal(unsaved ? [] : [id], saved);
        foreach (var later in new[] { now.AddMinutes(2), now.AddHours(1) })
        {
            Assert.Equal(["ordinary"], (await _test.WithDbAsync(db => Sessions.FindActiveAsync(db, [id, "ordinary"], later, Ct))).Keys);
            Assert.Equal(default, await _test.WithDbAsync(db => Sessions.ReadAsync(db, id, later, Ct)));
        }

        Assert.Equal([id], await _test.WithDbAsync(db => db.Sessions.Where(s => s.Revoked).Select(s => s.Id).ToListAsync(Ct)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_app_answers_no_from_the_refusal_on_also_while_it_cant_be_saved(bool inAChange)
    {
        var app = new Uri("/api/v2/auth/4", UriKind.Relative);
        var user = await _test.AddUserAsync("alice", GroupLevels.User);
        _test.Time.ClockSet = TimeSpan.FromHours(1);
        using var client = await _test.SignedInClientAsync(user);
        // Remembered for the next requests, whose clock says it's still fresh.
        Assert.Equal(HttpStatusCode.OK, await OpenAsync(client, app));
        var id = await _test.WithDbAsync(db => db.Sessions.Select(s => s.Id).SingleAsync(Ct));

        _test.Time.ClockSet = TimeSpan.Zero;
        await _test.WithDbAsync(async db =>
        {
            // Holds the database: a read in this change doesn't save, and one beside it can't.
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, Ct);
            Assert.Equal(default, inAChange
                ? await Sessions.ReadAsync(db, id, Now, Ct)
                : await _test.WithDbAsync(other => Sessions.ReadAsync(other, id, Now, Ct)));
            Assert.Equal(HttpStatusCode.Unauthorized, await OpenAsync(client, app));
            Assert.False(await db.Sessions.Where(s => s.Id == id).Select(s => s.Revoked).SingleAsync(Ct));
            return 0;
        });

        // Once it can be saved, the next request does.
        Assert.Equal(HttpStatusCode.Unauthorized, await OpenAsync(client, app));
        Assert.True(await _test.WithDbAsync(db => db.Sessions.Where(s => s.Id == id).Select(s => s.Revoked).SingleAsync(Ct)));
    }

    private static async Task<HttpStatusCode> OpenAsync(HttpClient client, Uri? address = null)
    {
        using var page = await client.GetAsync(address ?? Page, Ct);
        return page.StatusCode;
    }
}
