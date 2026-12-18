using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations.Deluge;
using HomePort.Integrations.Downloaders;
using HomePort.Integrations.Nzbget;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.Transmission;

namespace HomePort.Tests.Downloaders;

/// <summary>Credentials an app refused are tried once per pause, however many card loads arrive at the same time.</summary>
public sealed class DownloaderCooldownTests : IDisposable
{
    private const int Loads = 8;

    private readonly DownloaderTestApp _app = new();

    public void Dispose() => _app.Dispose();

    public static TheoryData<string> Apps => ["sabnzbd", "nzbget", "transmission", "deluge"];

    [Theory]
    [MemberData(nameof(Apps))]
    public async Task Concurrent_loads_with_refused_credentials_reach_the_app_once(string type)
    {
        var fake = await SetUpAsync(type, valid: false);
        using var user = await _app.UserAsync();

        var cards = await Task.WhenAll(Enumerable.Range(0, Loads).Select(_ => DownloaderTestApp.DataAsync(user, type)));
        var compat = await CompatCalls.GetAsync(user, $"/api/v2/homepage/{type}/queue");

        Assert.All(cards, card => Assert.False(JsonElement.Parse(card.Body).GetProperty("ok").GetBoolean()));
        Assert.Equal(HttpStatusCode.Conflict, compat.Status);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task Concurrent_first_loads_sign_in_to_deluge_once()
    {
        await SetUpAsync("deluge", valid: true);
        using var user = await _app.UserAsync();

        var cards = await Task.WhenAll(Enumerable.Range(0, Loads).Select(_ => DownloaderTestApp.DataAsync(user, "deluge")));

        Assert.All(cards, card => Assert.Equal(HttpStatusCode.OK, card.Status));
        Assert.Equal(1, _app.Deluge.Logins);
    }

    [Fact]
    public async Task After_the_password_changes_in_the_app_concurrent_loads_send_the_old_one_once()
    {
        await SetUpAsync("transmission", valid: true);
        using var user = await _app.UserAsync();
        Assert.Equal(HttpStatusCode.OK, (await DownloaderTestApp.DataAsync(user, "transmission")).Status);
        var before = _app.Transmission.Requests.Count;

        _app.Transmission.AcceptedPassword = "changed-synthetic-password";
        var cards = await Task.WhenAll(Enumerable.Range(0, Loads).Select(_ => DownloaderTestApp.DataAsync(user, "transmission")));

        Assert.All(cards, card => Assert.False(JsonElement.Parse(card.Body).GetProperty("ok").GetBoolean()));
        Assert.Equal(before + 1, _app.Transmission.Requests.Count);
    }

    [Theory]
    [InlineData(DownloaderOutcome.Refused)]
    [InlineData(DownloaderOutcome.Ok)]
    public async Task A_late_answer_for_old_credentials_keeps_the_pause_of_the_new_ones(DownloaderOutcome late)
    {
        var sessions = new DownloaderSessions(new ManualClock(DateTimeOffset.UnixEpoch));
        var old = new TaskCompletionSource<DownloaderSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        Task<DownloaderSnapshot> Refuse(CancellationToken token)
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(DownloaderSnapshot.Refused);
        }

        var stale = sessions.CheckedAsync("transmission", "old-key", _ => old.Task, DownloaderTestApp.Cancel);
        Assert.Equal(DownloaderOutcome.Refused, (await sessions.CheckedAsync("transmission", "new-key", Refuse, DownloaderTestApp.Cancel)).Outcome);
        old.SetResult(late == DownloaderOutcome.Ok ? new DownloaderSnapshot(DownloaderOutcome.Ok, []) : DownloaderSnapshot.Refused);
        await stale;

        Assert.True(sessions.IsPaused("transmission", "new-key"));
        Assert.Equal(DownloaderOutcome.Refused, (await sessions.CheckedAsync("transmission", "new-key", Refuse, DownloaderTestApp.Cancel)).Outcome);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task The_pause_ends_and_working_credentials_are_remembered()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        var sessions = new DownloaderSessions(clock);
        using var http = new HttpClient(_app.Sabnzbd, disposeHandler: false) { BaseAddress = new Uri(FakeSabnzbd.BaseUrl + "/") };
        var client = new SabnzbdClient(http);
        var settings = new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl };
        Task<DownloaderSnapshot> LoadAsync(string key) =>
            sessions.CheckedAsync("sabnzbd", DownloaderSessions.Key(settings, key), token => client.LoadAsync(key, token), DownloaderTestApp.Cancel);

        Assert.Equal(DownloaderOutcome.Refused, (await LoadAsync("wrong-synthetic")).Outcome);
        clock.Advance(DownloaderSessions.RefusedLoginPause - TimeSpan.FromSeconds(1));
        Assert.Equal(DownloaderOutcome.Refused, (await LoadAsync("wrong-synthetic")).Outcome);
        Assert.Single(_app.Sabnzbd.Requests);

        clock.Advance(TimeSpan.FromSeconds(2));
        await LoadAsync("wrong-synthetic");
        Assert.Equal(2, _app.Sabnzbd.Requests.Count);

        // Another key is another entry: tried at once, and once it worked it's remembered.
        Assert.Equal(DownloaderOutcome.Ok, (await LoadAsync(FakeSabnzbd.ApiKey)).Outcome);
        Assert.Equal(DownloaderSessions.Verified, sessions.Session("sabnzbd", DownloaderSessions.Key(settings, FakeSabnzbd.ApiKey)));
    }

    private async Task<FakeDownloader> SetUpAsync(string type, bool valid)
    {
        FakeDownloader fake = type switch
        {
            "sabnzbd" => _app.Sabnzbd,
            "nzbget" => _app.Nzbget,
            "transmission" => _app.Transmission,
            _ => _app.Deluge,
        };
        fake.Delay = TimeSpan.FromMilliseconds(100);
        var wrong = "wrong-synthetic";
        switch (type)
        {
            case "sabnzbd":
                await _app.SetUpAsync(type, new SabnzbdSettings { Url = FakeSabnzbd.BaseUrl }, SabnzbdSettings.ApiKeySecret, valid ? FakeSabnzbd.ApiKey : wrong, groupId: GroupLevels.User);
                break;
            case "nzbget":
                await _app.SetUpAsync(type, new NzbgetSettings { Url = FakeNzbget.BaseUrl, Username = FakeNzbget.Username }, NzbgetSettings.PasswordSecret, valid ? FakeNzbget.Password : wrong);
                break;
            case "transmission":
                await _app.SetUpAsync(type, new TransmissionSettings { Url = FakeTransmission.BaseUrl, Username = FakeTransmission.Username }, TransmissionSettings.PasswordSecret,
                    valid ? FakeTransmission.Password : wrong);
                break;
            default:
                await _app.SetUpAsync(type, new DelugeSettings { Url = FakeDeluge.BaseUrl }, DelugeSettings.PasswordSecret, valid ? FakeDeluge.Password : wrong);
                break;
        }

        return fake;
    }
}
