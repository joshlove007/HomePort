using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Tests.AdminApi;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Logbook;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Logbook;

/// <summary>Logbook intake (docs/logbook-events.md §3): signed events from an approved source.</summary>
public sealed class LogbookIntakeTests : IClassFixture<HalfwayFixture>
{
    private readonly HalfwayFixture _fixture;
    private readonly HomePortFactory _factory;

    public LogbookIntakeTests(HalfwayFixture fixture) => (_fixture, _factory) = (fixture, fixture.Factory);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_signed_event_is_accepted_once_and_stored_with_its_bytes()
    {
        using var sender = await PairAsync();
        var body = sender.Event("io.rigging.exposure.changed.v1", "alert", new { container = new { untrusted = "web" } }, subject: "host/ab/container/cd", critical: "tier0");

        Assert.Equal((HttpStatusCode.Accepted, "accepted"), await sender.SendAsync(body));
        Assert.Equal((HttpStatusCode.Accepted, "duplicate"), await sender.SendAsync(body));

        var entry = await _factory.QueryAsync(db => db.LogbookEntries.SingleAsync(e => e.Source == sender.Source, Cancel));
        Assert.Equal(("alert", "tier0", "host/ab/container/cd", sender.KeyId), (entry.Severity, entry.Critical, entry.Subject, entry.KeyId));
        Assert.Equal(body, Encoding.UTF8.GetString(entry.Body));
    }

    [Fact]
    public async Task Bad_signatures_sources_and_times_are_refused_in_order()
    {
        using var sender = await PairAsync();
        using var other = await PairAsync();
        var fine = sender.Event("io.rigging.plan.applied.v1", "info", new { });

        Assert.Equal((HttpStatusCode.BadRequest, "bad-signature"), await sender.SendAsync(fine, signWith: other));
        Assert.Equal((HttpStatusCode.BadRequest, "bad-signature"), await sender.SendAsync(fine, header: "keyid=\"x\", sig=\"y\""));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-envelope"), await sender.SendAsync(sender.Event("io.ship.plan.applied.v1", "info", new { })));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-envelope"), await sender.SendAsync(sender.Event("io.rigging.plan.applied.v1", "info", new { }, critical: "tier0")));
        Assert.Equal((HttpStatusCode.BadRequest, "source-mismatch"), await sender.SendAsync(other.Event("io.rigging.plan.applied.v1", "info", new { })));
        Assert.Equal((HttpStatusCode.BadRequest, "too-old"),
            await sender.SendAsync(sender.Event("io.rigging.plan.applied.v1", "info", new { }, time: DateTime.UtcNow.AddDays(-8))));
        Assert.Equal((HttpStatusCode.Conflict, "time-ahead"),
            await sender.SendAsync(sender.Event("io.rigging.plan.applied.v1", "info", new { }, time: DateTime.UtcNow.AddMinutes(10))));
        Assert.Equal(0, await _factory.QueryAsync(db => db.LogbookEntries.CountAsync(e => e.Source == sender.Source, Cancel)));
    }

    [Fact]
    public async Task A_pending_source_waits()
    {
        using var sender = await PairAsync(approve: false);

        Assert.Equal((HttpStatusCode.Forbidden, "source-pending"), await sender.SendAsync(sender.Event("io.rigging.plan.applied.v1", "info", new { })));
    }

    [Fact]
    public async Task Heartbeats_move_last_heard_are_not_entries_and_have_their_own_limit()
    {
        using var sender = await PairAsync();
        var beat = sender.Event(LogbookEvent.HeartbeatType, "info", new { queued = 3 });

        Assert.Equal((HttpStatusCode.Accepted, "accepted"), await sender.SendAsync(beat));
        Assert.Equal((HttpStatusCode.Accepted, "duplicate"), await sender.SendAsync(beat));
        // The id is taken, whatever type a later body gives it.
        Assert.Equal((HttpStatusCode.Accepted, "duplicate"),
            await sender.SendAsync(beat.Replace(LogbookEvent.HeartbeatType, "io.rigging.plan.applied.v1", StringComparison.Ordinal)));

        var source = await _factory.QueryAsync(db => db.LogbookSources.SingleAsync(s => s.Source == sender.Source, Cancel));
        Assert.Equal(3, source.Queued);
        Assert.NotNull(source.LastHeard);
        Assert.Equal(0, await _factory.QueryAsync(db => db.LogbookEntries.CountAsync(e => e.Source == sender.Source, Cancel)));
        Assert.Equal((HttpStatusCode.TooManyRequests, "rate-limited"), await sender.SendAsync(sender.Event(LogbookEvent.HeartbeatType, "info", new { queued = 0 })));
        Assert.Equal((HttpStatusCode.Accepted, "accepted"), await sender.SendAsync(sender.Event("io.rigging.plan.applied.v1", "info", new { })));
    }

    [Theory]
    [InlineData("warning", """{"dropped":{"info":1,"warning":0,"alert":0},"since":"2026-12-22T14:30:05.123Z"}""", true)]
    [InlineData("warning", """{"dropped":{"info":0,"warning":0,"alert":0},"since":"2026-12-22T14:30:05.123Z"}""", false)]
    [InlineData("alert", """{"dropped":{"info":1,"warning":0,"alert":0},"since":"2026-12-22T14:30:05.123Z"}""", false)]
    [InlineData("warning", """{"dropped":{"info":1,"warning":0,"alert":0},"since":"2026-12-22"}""", false)]
    public void Loss_reports_are_checked_exactly(string severity, string data, bool accepted)
    {
        var body = $$"""{"specversion":"1.0","id":"{{new string('a', 32)}}","source":"rigging://{{new string('b', 32)}}","type":"{{LogbookEvent.DroppedType}}","time":"2026-12-22T14:30:05.123Z","datacontenttype":"application/json","severity":"{{severity}}","data":{{data}}}""";

        Assert.Equal(accepted, LogbookEvents.Parse(Encoding.UTF8.GetBytes(body), "rigging") is not null);
    }

    [Fact]
    public void A_source_has_60_events_a_minute()
    {
        using var limits = new LogbookLimits();

        Assert.All(Enumerable.Range(0, 60), _ => Assert.Null(limits.TakeSource("rigging://a", heartbeat: false)));
        Assert.True(limits.TakeSource("rigging://a", heartbeat: false) >= 1);
        Assert.Null(limits.TakeSource("rigging://b", heartbeat: false));
    }

    [Fact]
    public async Task A_refilled_source_gets_only_what_refilled()
    {
        using var limits = new LogbookLimits();
        // Started before anything is taken, so no refill goes unmeasured; a slow runner only raises the bound.
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var admitted = 0;
        while (admitted <= 60 && elapsed.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (limits.TakeSource("rigging://a", heartbeat: false) is null)
            {
                admitted++;
            }
            else
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), Cancel);
            }
        }

        admitted += Enumerable.Range(0, 50).Count(_ => limits.TakeSource("rigging://a", heartbeat: false) is null);

        // The burst, then one a second, whatever fraction of the next one has built up.
        Assert.InRange(admitted, 61, 61 + (int)elapsed.Elapsed.TotalSeconds);
    }

    [Fact]
    public async Task A_rotation_swaps_the_key_and_the_old_one_drains_only_earlier_events()
    {
        using var sender = await PairAsync();
        var (status, homeport) = await sender.GetStatusAsync();
        Assert.Equal(HttpStatusCode.OK, status);
        var oldKey = sender.Key;
        var oldId = sender.KeyId;
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var nextId = LogbookKeys.KeyId(next.ExportSubjectPublicKeyInfo());
        var rotation = sender.Rotation(homeport.GetProperty("homeportId").GetString()!, next, generation: 1);

        var accepted = await sender.RotateAsync(rotation, oldKey, oldId);
        Assert.Equal((HttpStatusCode.OK, nextId, 1), (accepted.Status, accepted.Body.GetProperty("keyId").GetString(), accepted.Body.GetProperty("generation").GetInt32()));
        var retry = await sender.RotateAsync(rotation, oldKey, oldId);
        Assert.Equal(accepted.Body.GetProperty("oldKeyRetiresAt").GetString(), retry.Body.GetProperty("oldKeyRetiresAt").GetString());
        Assert.Equal(oldId, (await sender.GetStatusAsync()).Body.GetProperty("drainingKeyId").GetString());
        Assert.Equal(1, await _factory.QueryAsync(db => db.LogbookEntries.CountAsync(e => e.Source == sender.Source && e.Type == LogbookRotation.RotatedType, Cancel)));

        sender.Use(next);
        var anyType = "io.rigging.plan.applied.v1";
        Assert.Equal((HttpStatusCode.Accepted, "accepted"), await sender.SendAsync(sender.Event(anyType, "info", new { })));
        var body = sender.Event(anyType, "info", new { });
        Assert.Equal((HttpStatusCode.Accepted, "accepted"), await sender.SendAsync(body, header: Sender.Header(oldKey, oldId, "logbook/event/v1\n", body)));

        using var third = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var tooSoon = await sender.RotateAsync(sender.Rotation(homeport.GetProperty("homeportId").GetString()!, third, generation: 2), next, nextId);
        Assert.Equal((HttpStatusCode.Conflict, "rotation-in-progress"), (tooSoon.Status, tooSoon.Body.GetProperty("code").GetString()));
        Assert.True(tooSoon.Body.TryGetProperty("oldKeyRetiresAt", out _));

        // As if the rotation was ten minutes ago: an event from now is past the old key's cutoff.
        await RetiresAsync(sender.Source, DateTime.UtcNow.AddMinutes(5));
        body = sender.Event(anyType, "info", new { });
        Assert.Equal((HttpStatusCode.BadRequest, "bad-signature"), await sender.SendAsync(body, header: Sender.Header(oldKey, oldId, "logbook/event/v1\n", body)));

        await RetiresAsync(sender.Source, DateTime.UtcNow.AddMinutes(-1));
        body = sender.Event(anyType, "info", new { }, time: DateTime.UtcNow.AddHours(-1));
        Assert.Equal((HttpStatusCode.BadRequest, "bad-signature"), await sender.SendAsync(body, header: Sender.Header(oldKey, oldId, "logbook/event/v1\n", body)));
        var reused = await sender.RotateAsync(sender.Rotation(homeport.GetProperty("homeportId").GetString()!, oldKey, generation: 2), next, nextId);
        Assert.Equal("key-reused", reused.Body.GetProperty("code").GetString());
        var malformed = sender.Rotation(homeport.GetProperty("homeportId").GetString()!, third, generation: 2).Replace(nextId, string.Empty, StringComparison.Ordinal);
        Assert.Equal("invalid-envelope", (await sender.RotateAsync(malformed, next, nextId)).Body.GetProperty("code").GetString());

        // Revoking ends the drain at once.
        await RetiresAsync(sender.Source, DateTime.UtcNow.AddMinutes(10));
        await _factory.UpdateAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, LogbookSourceState.Revoked), Cancel));
        Assert.False((await sender.GetStatusAsync()).Body.TryGetProperty("drainingKeyId", out _));
    }

    [Fact]
    public async Task A_silent_source_is_noted_once_until_its_next_heartbeat()
    {
        using var sender = await PairAsync();
        var approved = DateTime.UtcNow.AddHours(-2);
        await _factory.UpdateAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Approved, approved), Cancel));
        var notifier = _factory.Services.GetRequiredService<LogbookNotifier>();

        await notifier.ScanAsync(Cancel);
        await notifier.ScanAsync(Cancel);
        Assert.Equal(1, await NotesAsync(sender.Source, LogbookSilence.SilentType));

        Assert.Equal((HttpStatusCode.Accepted, "accepted"), await sender.SendAsync(sender.Event(LogbookEvent.HeartbeatType, "info", new { queued = 0 })));
        Assert.Equal(1, await NotesAsync(sender.Source, LogbookSilence.HeardType));
        Assert.Null(await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source).Select(s => s.SilentSince).SingleAsync(Cancel)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_source_heard_while_the_clock_ran_ahead_is_still_noted_when_silent(bool heard)
    {
        using var sender = await PairAsync();
        var (ahead, before) = (DateTime.UtcNow.AddDays(40), DateTime.UtcNow.AddHours(-2));
        await SetAsync(heard ? before : ahead, heard ? ahead : null);
        var notifier = _factory.Services.GetRequiredService<LogbookNotifier>();

        // Not at once: its next heartbeat may be on the way.
        await notifier.ScanAsync(Cancel);
        Assert.Equal(0, await NotesAsync(sender.Source, LogbookSilence.SilentType));
        var source = await SourceAsync();
        Assert.InRange((source.LastHeard ?? source.Approved)!.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));

        await SetAsync(before, heard ? before : null);
        await notifier.ScanAsync(Cancel);
        Assert.Equal(1, await NotesAsync(sender.Source, LogbookSilence.SilentType));

        // A heartbeat puts the time right too.
        await SetAsync(before, ahead);
        Assert.Equal((HttpStatusCode.Accepted, "accepted"), await sender.SendAsync(sender.Event(LogbookEvent.HeartbeatType, "info", new { queued = 0 })));
        Assert.True((await SourceAsync()).LastHeard < DateTime.UtcNow.AddMinutes(1));

        Task SetAsync(DateTime approved, DateTime? lastHeard) => _factory.UpdateAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Approved, approved).SetProperty(x => x.LastHeard, lastHeard), Cancel));
        Task<LogbookSource> SourceAsync() => _factory.QueryAsync(db => db.LogbookSources.AsNoTracking().SingleAsync(s => s.Source == sender.Source, Cancel));
    }

    private Task<int> NotesAsync(string source, string type) =>
        _factory.QueryAsync(db => db.LogbookEntries.CountAsync(e => e.Source == source && e.Type == type, Cancel));

    private Task RetiresAsync(string source, DateTime when) => _factory.UpdateAsync(db => db.LogbookSources.Where(s => s.Source == source)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PreviousKeyRetires, when), Cancel));

    [Fact]
    public async Task A_token_revoked_just_before_the_save_changes_nothing()
    {
        using (var registering = await PairAsync(revokedMeanwhile: true))
        {
            Assert.False(await _factory.QueryAsync(db => db.LogbookSources.AnyAsync(s => s.Source == registering.Source, Cancel)));
        }

        using (var sender = await PairAsync())
        {
            RevokeBeforeSave(sender.Source);
            Assert.Equal((HttpStatusCode.Unauthorized, "auth.token-refused"), await sender.SendAsync(sender.Event("io.rigging.plan.applied.v1", "info", new { })));
            Assert.Null(_fixture.BeforeLock);
            Assert.False(await _factory.QueryAsync(db => db.LogbookEntries.AnyAsync(e => e.Source == sender.Source, Cancel)));
        }

        using var rotating = await PairAsync();
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var homeportId = (await rotating.GetStatusAsync()).Body.GetProperty("homeportId").GetString()!;
        RevokeBeforeSave(rotating.Source);

        var (status, body) = await rotating.RotateAsync(rotating.Rotation(homeportId, next, generation: 1), rotating.Key, rotating.KeyId);

        Assert.Null(_fixture.BeforeLock);
        Assert.Equal((HttpStatusCode.Unauthorized, "auth.token-refused"), (status, body.GetProperty("code").GetString()));
        Assert.Null(await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.Source == rotating.Source).Select(s => s.PreviousKey).SingleAsync(Cancel)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_token_that_ends_before_its_source_disconnects_is_refused_without_the_reason(bool revoked)
    {
        using var sender = await PairAsync();
        var token = (await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source).Select(s => s.TokenId).SingleAsync(Cancel)))!.Value;
        EndBeforeSave(token, revoked);

        Assert.Equal((HttpStatusCode.Unauthorized, "auth.token-refused", "The token was refused."), await sender.DeleteAsync("logbook/sources/me"));

        Assert.Null(_fixture.BeforeLock);
        Assert.Empty(await DisconnectsAsync(sender));
        Assert.False(await _factory.QueryAsync(db => db.LogbookEntries.AnyAsync(e => e.Source == sender.Source, Cancel)));

        // The tokens route keeps its own documented answers.
        using var other = await PairAsync();
        token = (await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.Source == other.Source).Select(s => s.TokenId).SingleAsync(Cancel)))!.Value;
        EndBeforeSave(token, revoked);

        var (status, code, _) = await other.DeleteAsync("tokens/" + token.ToString(CultureInfo.InvariantCulture));

        Assert.Null(_fixture.BeforeLock);
        Assert.Equal((HttpStatusCode.Unauthorized, revoked ? "auth.token-revoked" : "auth.token-expired"), (status, code));
    }

    private void EndBeforeSave(int token, bool revoked) => _fixture.BeforeLock = () => _factory.UpdateAsync(db => revoked
        ? db.ApiTokens.Where(t => t.Id == token).ExecuteUpdateAsync(t => t.SetProperty(x => x.Revoked, DateTime.UtcNow), Cancel)
        : db.ApiTokens.Where(t => t.Id == token).ExecuteUpdateAsync(t => t.SetProperty(x => x.Expires, DateTime.UtcNow.AddMinutes(-1)), Cancel));

    private void RevokeBeforeSave(string source) => _fixture.BeforeLock = () => _factory.UpdateAsync(async db =>
    {
        var tokenId = await db.LogbookSources.Where(s => s.Source == source).Select(s => s.TokenId).SingleAsync(Cancel);
        await db.ApiTokens.Where(t => t.Id == tokenId).ExecuteUpdateAsync(t => t.SetProperty(x => x.Revoked, DateTime.UtcNow), Cancel);
    });

    [Fact]
    public async Task A_source_that_revokes_its_own_token_is_noted_once()
    {
        using var sender = await PairAsync();

        Assert.Equal(HttpStatusCode.NoContent, await sender.DisconnectAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, await sender.DisconnectAsync());

        var note = await _factory.QueryAsync(db => db.LogbookEntries.SingleAsync(e => e.Source == sender.Source, Cancel));
        Assert.Equal((LogbookSources.DisconnectedType, "warning", string.Empty, LogbookNotify.None), (note.Type, note.Severity, note.KeyId, note.Notify));
        Assert.Contains("Rigging disconnected itself", Encoding.UTF8.GetString(note.Body), StringComparison.Ordinal);
        Assert.Single(await DisconnectsAsync(sender));
    }

    [Fact]
    public async Task A_source_that_revokes_its_token_by_id_is_noted_too()
    {
        using var sender = await PairAsync();
        var token = (await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source).Select(s => s.TokenId).SingleAsync(Cancel)))!.Value;

        Assert.Equal((HttpStatusCode.NoContent, null, null), await sender.DeleteAsync("tokens/" + token.ToString(CultureInfo.InvariantCulture)));

        Assert.Equal(LogbookSources.DisconnectedType, await _factory.QueryAsync(db => db.LogbookEntries.Where(e => e.Source == sender.Source).Select(e => e.Type).SingleAsync(Cancel)));
        Assert.Single(await DisconnectsAsync(sender));
    }

    [Fact]
    public async Task Of_two_disconnects_at_once_only_one_is_noted()
    {
        using var sender = await PairAsync();
        // The other one commits after this one's token was accepted and before it takes the write lock.
        var other = HttpStatusCode.Unused;
        _fixture.BeforeLock = async () =>
        {
            Task<HttpStatusCode> running;
            // Not on this request's flow, so the other one is a request of its own.
            using (ExecutionContext.SuppressFlow())
            {
                running = Task.Run(sender.DisconnectAsync, Cancel);
            }

            other = await running;
        };

        Assert.Equal((HttpStatusCode.Unauthorized, "auth.token-refused", "The token was refused."), await sender.DeleteAsync("logbook/sources/me"));

        Assert.Equal(HttpStatusCode.NoContent, other);
        Assert.Single(await DisconnectsAsync(sender));
        Assert.Equal(1, await _factory.QueryAsync(db => db.LogbookEntries.CountAsync(e => e.Source == sender.Source, Cancel)));
    }

    [Theory]
    [InlineData(LogbookSourceState.Pending)]
    [InlineData(LogbookSourceState.Revoked)]
    public async Task A_source_that_wasnt_connected_isnt_noted_when_its_token_goes(LogbookSourceState state)
    {
        using var sender = await PairAsync();
        await _factory.UpdateAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source).ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state), Cancel));

        Assert.Equal(HttpStatusCode.NoContent, await sender.DisconnectAsync());

        Assert.Empty(await DisconnectsAsync(sender));
        Assert.Equal(0, await _factory.QueryAsync(db => db.LogbookEntries.CountAsync(e => e.Source == sender.Source, Cancel)));
    }

    [Fact]
    public async Task An_Admin_revoking_the_token_isnt_noted_as_the_source_disconnecting()
    {
        using var sender = await PairAsync();
        var admin = await _factory.AddUserAsync("sam-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        var token = await _factory.QueryAsync(db => db.LogbookSources.Where(s => s.Source == sender.Source).Select(s => s.TokenId).SingleAsync(Cancel));
        await using var scope = _factory.Services.CreateAsyncScope();

        Assert.Null(await ApiTokensAdmin.RevokeAsync(Confirmed.Page(scope.ServiceProvider, admin), token!.Value, null, Cancel));

        Assert.Equal(HttpStatusCode.Unauthorized, await sender.DisconnectAsync());
        Assert.Empty(await DisconnectsAsync(sender));
    }

    private async Task<List<AuditEntry>> DisconnectsAsync(Sender sender) =>
        [.. (await _factory.AuditAsync(LogbookSources.DisconnectedAction)).Where(a => a.Detail!.EndsWith($" '{sender.Source}'", StringComparison.Ordinal))];

    private async Task<Sender> PairAsync(bool approve = true, bool revokedMeanwhile = false)
    {
        var owner = await _factory.AddUserAsync("alex-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        await using var scope = _factory.Services.CreateAsyncScope();
        var page = Confirmed.Page(scope.ServiceProvider, owner);
        var (created, error) = await ApiTokensAdmin.CreateAsync(page,
            new ApiTokensAdmin.TokenRequest(null, 30, [AgentScopes.LogbookWrite]) { Kind = ApiToken.KindService, AgentName = "Rigging on nas", OwnerScope = "rigging" }, Cancel);
        Assert.Null(error);

        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = key.ExportSubjectPublicKeyInfo();
        var source = "rigging://" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created!.Token);
        var registration = JsonSerializer.Serialize(new { source, name = "Rigging", publicKey = Convert.ToBase64String(spki), sourceUrl = "https://rigging.example.com" });
        if (revokedMeanwhile)
        {
            _fixture.BeforeLock = () => _factory.UpdateAsync(db => db.ApiTokens.Where(t => t.UserId == owner.Id).ExecuteUpdateAsync(t => t.SetProperty(x => x.Revoked, DateTime.UtcNow), Cancel));
        }

        using var registered = await client.PostAsync(new Uri("/api/admin/v1/logbook/sources", UriKind.Relative),
            new StringContent(registration, Encoding.UTF8, "application/json"), Cancel);
        Assert.Null(_fixture.BeforeLock);
        Assert.Equal(revokedMeanwhile ? HttpStatusCode.Unauthorized : HttpStatusCode.Created, registered.StatusCode);
        if (approve && !revokedMeanwhile)
        {
            await _factory.UpdateAsync(db => db.LogbookSources.Where(s => s.Source == source)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, LogbookSourceState.Approved), Cancel));
        }

        return new Sender(client, key, LogbookKeys.KeyId(spki), source);
    }

    private sealed class Sender(HttpClient client, ECDsa key, string keyId, string source) : IDisposable
    {
        public string Source => source;

        public string KeyId => keyId;

        public ECDsa Key => key;

        public async Task<HttpStatusCode> DisconnectAsync()
        {
            using var response = await client.DeleteAsync(new Uri("/api/admin/v1/logbook/sources/me", UriKind.Relative), Cancel);
            return response.StatusCode;
        }

        public async Task<(HttpStatusCode Status, string? Code, string? Title)> DeleteAsync(string path)
        {
            using var response = await client.DeleteAsync(new Uri("/api/admin/v1/" + path, UriKind.Relative), Cancel);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return (response.StatusCode, null, null);
            }

            var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
            return (response.StatusCode, body.GetProperty("code").GetString(), body.GetProperty("title").GetString());
        }

        public void Use(ECDsa next) => (key, keyId) = (next, LogbookKeys.KeyId(next.ExportSubjectPublicKeyInfo()));

        public static string Header(ECDsa signer, string signerId, string tag, string body)
        {
            var signature = signer.SignData(Encoding.UTF8.GetBytes(tag + body), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return $"keyid=\"{signerId}\", sig=\"{Base64Url.EncodeToString(signature)}\"";
        }

        private string InstallId => source[(source.IndexOf("://", StringComparison.Ordinal) + 3)..];

        public string Rotation(string homeportId, ECDsa next, int generation) => JsonSerializer.Serialize(new
        {
            homeportId,
            source,
            oldKeyId = keyId,
            newPublicKey = Convert.ToBase64String(next.ExportSubjectPublicKeyInfo()),
            generation,
            expires = DateTime.UtcNow.AddMinutes(5).ToString(LogbookEvent.TimeFormat, CultureInfo.InvariantCulture),
        });

        public async Task<(HttpStatusCode Status, JsonElement Body)> RotateAsync(string body, ECDsa signer, string signerId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/v1/logbook/sources/{InstallId}/rotations")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation(LogbookSignature.Header, Header(signer, signerId, "logbook/key-rotation/v1\n", body));
            using var response = await client.SendAsync(request, Cancel);
            return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)));
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> GetStatusAsync()
        {
            using var response = await client.GetAsync(new Uri($"/api/admin/v1/logbook/sources/{InstallId}", UriKind.Relative), Cancel);
            return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel)));
        }

        public string Event(string type, string severity, object data, string? subject = null, string? critical = null, DateTime? time = null)
        {
            var members = new Dictionary<string, object>
            {
                ["specversion"] = "1.0",
                ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                ["source"] = source,
                ["type"] = type,
                ["time"] = (time ?? DateTime.UtcNow).ToString(LogbookEvent.TimeFormat, CultureInfo.InvariantCulture),
                ["datacontenttype"] = "application/json",
                ["severity"] = severity,
                ["data"] = data,
            };
            if (subject is not null)
            {
                members["subject"] = subject;
            }

            if (critical is not null)
            {
                members["critical"] = critical;
            }

            return JsonSerializer.Serialize(members);
        }

        public async Task<(HttpStatusCode, string?)> SendAsync(string body, Sender? signWith = null, string? header = null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            var signature = (signWith ?? this).Key.SignData([.. "logbook/event/v1\n"u8, .. bytes], HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/v1/logbook/events") { Content = new ByteArrayContent(bytes) };
            request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/cloudevents+json");
            request.Headers.TryAddWithoutValidation(LogbookSignature.Header, header ?? $"keyid=\"{keyId}\", sig=\"{Base64Url.EncodeToString(signature)}\"");
            using var response = await client.SendAsync(request, Cancel);
            var answer = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancel));
            return (response.StatusCode, answer.TryGetProperty(response.IsSuccessStatusCode ? "status" : "code", out var code) ? code.GetString() : null);
        }

        public void Dispose()
        {
            client.Dispose();
            key.Dispose();
        }
    }
}
