using System.Net;
using System.Text.Json;
using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Trakt;
using HomePort.Tests.Monitors;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Arr;
using HomePort.Web.Homepage.Widgets.Trakt;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.PvrCalendars;

/// <summary>The Trakt card, its compat routes, the account link and token renewal, against a fake api.trakt.tv.</summary>
public sealed class TraktWidgetTests : IDisposable
{
    private const string ClientId = "synthetic-client-id";
    private const string ClientSecret = "synthetic-client-secret";
    private const string CompatPath = "/api/v2/homepage/trakt/calendar";
    private const string RedirectUri = "http://localhost/api/v2/oauth/trakt";

    private readonly MonitorTestApp _app = new(TraktFeed.ClientName, TimeSpan.FromMinutes(2));
    private readonly Lock _lock = new();
    private string _access = "synthetic-access-1";
    private string _refresh = "synthetic-refresh-1";
    private int _issued = 1;
    private int _refreshes;
    private HttpStatusCode? _tokenAnswer;
    private Action? _onRenewal;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.Local).DateTime);

    public TraktWidgetTests() => _app.Upstream.Respond = Respond;

    public void Dispose() => _app.Dispose();

    /// <summary>Trakt as its API docs describe it, for one made-up account whose tokens rotate on every renewal.</summary>
    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.RequestUri.Host != "api.trakt.tv" || !request.Headers.TryGetValues("trakt-api-key", out var keys) || keys.Single() != ClientId ||
            request.Headers.GetValues("trakt-api-version").Single() != "2")
        {
            return FakeUpstream.Status(HttpStatusCode.Forbidden);
        }

        if (path == "/oauth/token")
        {
            using var reader = new StreamReader(request.Content!.ReadAsStream());
            return Token(JsonElement.Parse(reader.ReadToEnd()));
        }

        lock (_lock)
        {
            if (request.Headers.Authorization?.ToString() != "Bearer " + _access)
            {
                return FakeUpstream.Status(HttpStatusCode.Unauthorized);
            }
        }

        if (path.StartsWith("/calendars/my/shows/", StringComparison.Ordinal))
        {
            var aired = new DateTimeOffset(Today.AddDays(1).ToDateTime(new TimeOnly(20, 0)), TimeZoneInfo.Local.GetUtcOffset(Today.AddDays(1).ToDateTime(new TimeOnly(20, 0))));
            return FakeUpstream.Json(JsonSerializer.Serialize(new[]
            {
                new
                {
                    first_aired = aired.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
                    episode = new { season = 2, number = 3, title = "Synthetic Episode", ids = new { trakt = 501 } },
                    show = new { title = "Made Up Show", year = 2024, ids = new { trakt = 77 } },
                },
            }));
        }

        if (path.StartsWith("/calendars/my/movies/", StringComparison.Ordinal))
        {
            return FakeUpstream.Json(JsonSerializer.Serialize(new[]
            {
                new { released = Today.AddDays(3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), movie = new { title = "Synthetic Film", year = 2026, ids = new { trakt = 9001 } } },
            }));
        }

        return path == "/users/settings" ? FakeUpstream.Json("""{"user": {"username": "synthetic-viewer", "private": false}}""") : FakeUpstream.Status(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Token(JsonElement body)
    {
        string Field(string name) => body.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;
        if (_tokenAnswer is { } status)
        {
            return FakeUpstream.Status(status);
        }

        lock (_lock)
        {
            var ok = Field("client_id") == ClientId && Field("client_secret") == ClientSecret && Field("redirect_uri") == RedirectUri &&
                (Field("grant_type") == "refresh_token" ? Field("refresh_token") == _refresh : Field("grant_type") == "authorization_code" && Field("code") == "good-code");
            if (!ok)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error": "invalid_grant"}""", System.Text.Encoding.UTF8, "application/json") };
            }

            _refreshes += Field("grant_type") == "refresh_token" ? 1 : 0;
            if (Field("grant_type") == "refresh_token")
            {
                _onRenewal?.Invoke();
            }

            _issued++;
            _access = $"synthetic-access-{_issued}";
            _refresh = $"synthetic-refresh-{_issued}";
            var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return FakeUpstream.Json(JsonSerializer.Serialize(new { access_token = _access, token_type = "bearer", expires_in = 7_776_000, refresh_token = _refresh, scope = "public", created_at = created }));
        }
    }

    private async Task SetUpAsync(string? access = "synthetic-access-1", string expires = "", int groupId = GroupLevels.User, bool secret = true)
    {
        await _app.AddItemAsync(TraktWidget.TypeId, groupId: groupId);
        await _app.SaveAsync(TraktSettings.Section, new TraktSettings { ClientId = ClientId, AccessTokenExpires = expires, RedirectUri = RedirectUri });
        if (secret)
        {
            await _app.SetSecretAsync(TraktSettings.ClientSecretSecret, ClientSecret);
        }

        if (access is not null)
        {
            await _app.SetSecretAsync(TraktSettings.AccessTokenSecret, access);
            await _app.SetSecretAsync(TraktSettings.RefreshTokenSecret, "synthetic-refresh-1");
        }
    }

    [Fact]
    public async Task The_routes_run_the_gate_in_order_without_calling_trakt()
    {
        using var guest = _app.Factory.AnonymousClient();
        (await CompatCalls.GetAsync(guest, CompatPath)).AssertError(HttpStatusCode.Conflict, "homepageTraktEnabled module is not enabled");

        await _app.AddItemAsync(TraktWidget.TypeId, groupId: GroupLevels.PowerUser);
        using var user = await _app.UserAsync();
        using var power = await _app.UserAsync(GroupLevels.PowerUser);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Unauthorized, HomepageGate.NotApprovedMessage);
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "traktClientId was not supplied");
        await _app.SaveAsync(TraktSettings.Section, new TraktSettings { ClientId = ClientId });
        (await CompatCalls.GetAsync(power, CompatPath)).AssertError(HttpStatusCode.UnprocessableEntity, "traktAccessToken was not supplied");
        Assert.Equal(HttpStatusCode.Forbidden, (await MonitorTestApp.CardAsync(user, TraktWidget.TypeId)).Status);
        Assert.Empty(_app.Upstream.Requests);
    }

    [Fact]
    public async Task The_card_shows_the_accounts_shows_and_movies_without_any_token()
    {
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, TraktWidget.TypeId);
        var compat = await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal(HttpStatusCode.OK, status);
        var data = JsonElement.Parse(body);
        var days = data.GetProperty("days").EnumerateArray().ToList();
        Assert.Equal("Tomorrow", days[0].GetProperty("label").GetString());
        var show = days[0].GetProperty("events")[0];
        Assert.Equal(("Made Up Show", "S02E03 · Synthetic Episode", "20:00"),
            (show.GetProperty("title").GetString(), show.GetProperty("subtitle").GetString(), show.GetProperty("time").GetString()));
        Assert.Equal("Synthetic Film (2026)", days[1].GetProperty("events")[0].GetProperty("title").GetString());
        compat.AssertSuccess(null);
        Assert.Equal(["trakt-0-e501", "trakt-0-m9001"], compat.Data.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        // Fourteen days either way and a day more on each side: one month-long piece per kind, read once for both routes.
        var start = Today.AddDays(-15).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal([$"/calendars/my/movies/{start}/31", $"/calendars/my/shows/{start}/31"], _app.Upstream.Paths.Order());
        foreach (var text in new[] { body, compat.Data.GetRawText() })
        {
            Assert.DoesNotContain("synthetic-access", text, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-refresh", text, StringComparison.Ordinal);
            Assert.DoesNotContain(ClientSecret, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_long_window_is_read_in_month_long_pieces()
    {
        var window = CalendarWindow.For(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc, 60, 60);

        var pieces = TraktFeed.Pieces(window).ToList();

        Assert.Equal([31, 31, 31, 30], pieces.Select(p => p.Days));
        Assert.Equal(new DateOnly(2026, 10, 18), pieces[0].Start);
        Assert.Equal(window.Last.AddDays(1), pieces[^1].Start.AddDays(pieces[^1].Days - 1));
    }

    [Fact]
    public async Task A_refused_token_is_renewed_once_and_the_new_pair_replaces_the_old()
    {
        _access = "synthetic-access-2";
        _issued = 2;
        _refresh = "synthetic-refresh-1";
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, TraktWidget.TypeId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(JsonElement.Parse(body).TryGetProperty("failure", out _));
        Assert.Equal(1, _refreshes);
        Assert.Equal("synthetic-access-3", await _app.SecretAsync(TraktSettings.AccessTokenSecret));
        Assert.Equal("synthetic-refresh-3", await _app.SecretAsync(TraktSettings.RefreshTokenSecret));
        Assert.NotNull(TraktFeed.Expiry((await _app.SettingsAsync<TraktSettings>(TraktSettings.Section)).AccessTokenExpires));
        _app.AssertNotLogged("synthetic-access", "synthetic-refresh", ClientSecret);
    }

    [Fact]
    public async Task Viewers_arriving_together_renew_a_token_that_runs_out_only_once()
    {
        await SetUpAsync(expires: DateTimeOffset.UtcNow.AddHours(2).ToString("O"));
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var saved = await TraktFeed.ReadSavedAsync(services, Cancel);
        var keeper = services.GetRequiredService<TraktTokenKeeper>();

        var tokens = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => keeper.AccessTokenAsync(saved, refused: false, Cancel)));

        Assert.Equal(1, _refreshes);
        Assert.All(tokens, token => Assert.Equal("synthetic-access-2", token));
        Assert.Equal("synthetic-refresh-2", await _app.SecretAsync(TraktSettings.RefreshTokenSecret));
    }

    [Fact]
    public async Task A_token_trakt_wont_renew_is_a_credentials_failure()
    {
        _access = "synthetic-access-9";
        _refresh = "synthetic-refresh-other";
        await SetUpAsync();
        using var user = await _app.UserAsync();

        var data = JsonElement.Parse((await MonitorTestApp.CardAsync(user, TraktWidget.TypeId)).Body);

        Assert.Equal(HomepageCardFailure.Credentials, data.GetProperty("failure").GetString());
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.Conflict, "Trakt response error - Connect the account again");
        Assert.Equal("synthetic-access-1", await _app.SecretAsync(TraktSettings.AccessTokenSecret));
    }

    [Fact]
    public async Task An_unreachable_trakt_is_a_bad_gateway()
    {
        _app.Upstream.Down = true;
        await SetUpAsync();
        using var user = await _app.UserAsync();

        Assert.Equal(HttpStatusCode.BadGateway, (await MonitorTestApp.CardAsync(user, TraktWidget.TypeId)).Status);
        (await CompatCalls.GetAsync(user, CompatPath)).AssertError(HttpStatusCode.InternalServerError, "Trakt connection error");
        _app.AssertNotLogged("synthetic-access");
    }

    [Fact]
    public async Task An_admin_links_an_account_through_trakts_authorize_page()
    {
        await SetUpAsync(access: null);
        using var admin = await _app.UserAsync(GroupLevels.Admin);

        using var start = await admin.GetAsync(await StartUriAsync(_app.Factory), Cancel);
        var location = start.Headers.Location!;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(location.Query);
        using var back = await admin.GetAsync(new Uri($"/api/v2/oauth/trakt?code=good-code&state={Uri.EscapeDataString(query["state"]!)}", UriKind.Relative), Cancel);
        using var again = await admin.GetAsync(new Uri($"/api/v2/oauth/trakt?code=good-code&state={Uri.EscapeDataString(query["state"]!)}", UriKind.Relative), Cancel);

        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.Equal("https://trakt.tv/oauth/authorize", location.GetLeftPart(UriPartial.Path));
        Assert.Equal((ClientId, RedirectUri, "code"), (query["client_id"].ToString(), query["redirect_uri"].ToString(), query["response_type"].ToString()));
        var cookie = Assert.Single(start.Headers.GetValues("Set-Cookie"), c => c.StartsWith("homeport_trakt_link=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ClientSecret, location.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal("/admin/homepage/trakt?trakt=linked", back.Headers.Location!.OriginalString);
        Assert.Equal("/admin/homepage/trakt?trakt=expired", again.Headers.Location!.OriginalString);
        Assert.Equal("synthetic-access-2", await _app.SecretAsync(TraktSettings.AccessTokenSecret));
        Assert.Equal("synthetic-refresh-2", await _app.SecretAsync(TraktSettings.RefreshTokenSecret));
        Assert.Equal(RedirectUri, (await _app.SettingsAsync<TraktSettings>(TraktSettings.Section)).RedirectUri);
        Assert.Equal("Trakt account linked", Assert.Single(await _app.Factory.AuditAsync("homepage.update")).Detail);
        Assert.Single(_app.Upstream.Requests);
    }

    [Fact]
    public async Task A_state_is_used_once_even_when_the_cookie_is_sent_again()
    {
        await SetUpAsync(access: null);
        var admin = await _app.Factory.AddUserAsync(CompatCalls.Unique("traktadmin"), GroupLevels.Admin);
        // No cookie jar: the browser (or an attacker who copied it) can send the link cookie as often as it likes.
        using var client = _app.Factory.CreateClient(new() { AllowAutoRedirect = false, HandleCookies = false });
        using var signIn = await client.GetAsync(new Uri($"/test/signin?user={admin.Id}", UriKind.Relative), Cancel);
        var session = string.Join("; ", signIn.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        using var start = await SendAsync(client, (await StartUriAsync(_app.Factory)).OriginalString, session);
        var link = start.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("homeport_trakt_link=", StringComparison.Ordinal)).Split(';')[0];
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();
        var callback = $"/api/v2/oauth/trakt?code=good-code&state={Uri.EscapeDataString(state)}";

        var results = await Task.WhenAll(SendAsync(client, callback, $"{session}; {link}"), SendAsync(client, callback, $"{session}; {link}"));
        using var replay = await SendAsync(client, callback, $"{session}; {link}");

        Assert.Equal(["/admin/homepage/trakt?trakt=expired", "/admin/homepage/trakt?trakt=linked"], results.Select(r => r.Headers.Location!.OriginalString).Order());
        Assert.Equal("/admin/homepage/trakt?trakt=expired", replay.Headers.Location!.OriginalString);
        Assert.Single(_app.Upstream.Requests);
        foreach (var result in results)
        {
            result.Dispose();
        }
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string cookies)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add("Cookie", cookies);
        return client.SendAsync(request, Cancel);
    }

    // Where the settings page's Connect button goes, for the Admin added last.
    private static async Task<Uri> StartUriAsync(HomePortFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var admin = await scope.ServiceProvider.GetRequiredService<HomePortDb>().Users.Where(u => u.GroupId == GroupLevels.Admin).MaxAsync(u => u.Id, Cancel);
        return new("/" + TraktOAuth.StartPath(factory.Services.GetRequiredService<IMemoryCache>(), admin), UriKind.Relative);
    }

    [Fact]
    public async Task Connecting_starts_from_the_settings_page_and_each_start_works_once()
    {
        await SetUpAsync(access: null);
        using var other = await _app.UserAsync(GroupLevels.Admin);
        using var admin = await _app.UserAsync(GroupLevels.Admin);
        var link = await StartUriAsync(_app.Factory);

        using var bare = await admin.GetAsync(new Uri("/api/v2/oauth/trakt", UriKind.Relative), Cancel);
        using var notTheirs = await other.GetAsync(link, Cancel);
        using var started = await admin.GetAsync(link, Cancel);
        using var again = await admin.GetAsync(link, Cancel);

        foreach (var refused in new[] { bare, notTheirs, again })
        {
            Assert.Equal("/admin/homepage/trakt?trakt=expired", refused.Headers.Location!.OriginalString);
            Assert.False(refused.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith("homeport_trakt_link=", StringComparison.Ordinal)));
        }

        Assert.Equal("trakt.tv", started.Headers.Location!.Host);
    }

    [Fact]
    public async Task A_link_needs_its_own_state_an_admin_and_a_saved_app()
    {
        await SetUpAsync(access: null, secret: false);
        using var admin = await _app.UserAsync(GroupLevels.Admin);
        using var coAdmin = await _app.UserAsync(GroupLevels.CoAdmin);

        using var noApp = await admin.GetAsync(new Uri("/api/v2/oauth/trakt", UriKind.Relative), Cancel);
        await _app.SetSecretAsync(TraktSettings.ClientSecretSecret, ClientSecret);
        (await admin.GetAsync(await StartUriAsync(_app.Factory), Cancel)).Dispose();
        using var forged = await admin.GetAsync(new Uri("/api/v2/oauth/trakt?code=good-code&state=forged", UriKind.Relative), Cancel);
        using var denied = await coAdmin.GetAsync(new Uri("/api/v2/oauth/trakt", UriKind.Relative), Cancel);

        Assert.Equal("/admin/homepage/trakt?trakt=setup", noApp.Headers.Location!.OriginalString);
        Assert.Equal("/admin/homepage/trakt?trakt=expired", forged.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Empty(_app.Upstream.Requests);
        Assert.Null(await _app.SecretAsync(TraktSettings.AccessTokenSecret));
    }

    [Fact]
    public async Task The_admin_test_names_the_account_and_the_page_never_shows_a_secret()
    {
        await SetUpAsync();
        using var admin = await _app.UserAsync(GroupLevels.Admin);
        var page = await admin.GetStringAsync(new Uri(TraktWidget.SettingsPagePath, UriKind.Relative), Cancel);
        var user = await _app.Factory.QueryAsync(db => db.Users.AsNoTracking().OrderByDescending(u => u.Id).FirstAsync(Cancel));
        var session = await _app.Factory.QueryAsync(db => db.Sessions.AsNoTracking().FirstAsync(s => s.UserId == user.Id, Cancel));
        await using var scope = _app.Factory.Services.CreateAsyncScope();

        var test = await TraktAdmin.TestAsync(scope.ServiceProvider, new(user.Id, user.Username, GroupLevels.Admin, session.Id), Cancel);

        Assert.Equal((true, "Connected to Trakt as synthetic-viewer."), test);
        Assert.Contains(RedirectUri, page, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-access", page, StringComparison.Ordinal);
        Assert.DoesNotContain(ClientSecret, page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Renewal_and_the_shared_read_use_their_own_services_not_the_viewers()
    {
        await SetUpAsync(expires: DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        TraktSaved saved;
        TraktTokenKeeper keeper;
        await using (var request = _app.Factory.Services.CreateAsyncScope())
        {
            saved = await TraktFeed.ReadSavedAsync(request.ServiceProvider, Cancel);
            keeper = request.ServiceProvider.GetRequiredService<TraktTokenKeeper>();
        }

        // The viewer whose request started the read has gone; the read and the renewal carry on without its services.
        var window = TraktFeed.Window(_app.Factory.Services, saved.Settings);
        var reading = await TraktFeed.FetchAsync(_app.Factory.Services.GetRequiredService<IServiceScopeFactory>(), keeper, saved, window, Cancel);

        Assert.True(reading.Result.AnyOk);
        Assert.Equal(1, _refreshes);
        Assert.Equal("synthetic-refresh-2", await _app.SecretAsync(TraktSettings.RefreshTokenSecret));
    }

    [Fact]
    public async Task An_expired_token_trakt_cant_renew_right_now_is_a_retryable_error_not_wrong_credentials()
    {
        _access = "synthetic-access-2";
        _tokenAnswer = HttpStatusCode.ServiceUnavailable;
        await SetUpAsync(expires: DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        using var user = await _app.UserAsync();

        var (status, body) = await MonitorTestApp.CardAsync(user, TraktWidget.TypeId);
        // Within the renewal's back-off a refused token still reads as "try later".
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var saved = await TraktFeed.ReadSavedAsync(scope.ServiceProvider, Cancel);
        var later = await Record.ExceptionAsync(() => scope.ServiceProvider.GetRequiredService<TraktTokenKeeper>().AccessTokenAsync(saved, refused: true, Cancel));

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.DoesNotContain("credentials", body, StringComparison.Ordinal);
        Assert.IsType<HttpRequestException>(later);
        Assert.Equal("synthetic-refresh-1", await _app.SecretAsync(TraktSettings.RefreshTokenSecret));
    }

    [Fact]
    public async Task A_rotated_refresh_token_is_stored_even_when_the_waiting_read_gives_up()
    {
        await SetUpAsync();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        _onRenewal = waiting.Cancel;
        await using var scope = _app.Factory.Services.CreateAsyncScope();
        var saved = await TraktFeed.ReadSavedAsync(scope.ServiceProvider, Cancel);

        // Trakt rotates the tokens just as the read that asked runs out of time.
        await Record.ExceptionAsync(() => scope.ServiceProvider.GetRequiredService<TraktTokenKeeper>().AccessTokenAsync(saved, refused: true, waiting.Token));

        Assert.True(waiting.IsCancellationRequested);
        Assert.Equal("synthetic-refresh-2", await _app.SecretAsync(TraktSettings.RefreshTokenSecret));
        Assert.Equal("synthetic-access-2", await _app.SecretAsync(TraktSettings.AccessTokenSecret));
    }

    [Fact]
    public async Task A_rotated_refresh_token_is_stored_even_when_the_viewer_is_signed_out_meanwhile()
    {
        await SetUpAsync(access: "synthetic-access-old");
        using var user = await _app.UserAsync();
        _onRenewal = () => _app.Factory.UpdateAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Revoked, true), Cancel)).GetAwaiter().GetResult();

        await CompatCalls.GetAsync(user, CompatPath);

        Assert.Equal("synthetic-refresh-2", await _app.SecretAsync(TraktSettings.RefreshTokenSecret));
        Assert.Equal("synthetic-access-2", await _app.SecretAsync(TraktSettings.AccessTokenSecret));
    }

    [Fact]
    public async Task Linking_starts_on_the_public_host_so_the_state_cookie_comes_back()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "http://portal.example.test")] };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(TraktSettings.Section, new TraktSettings { ClientId = ClientId }, Cancel);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(TraktSettings.ClientSecretSecret, ClientSecret, Cancel);
        }

        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("traktpub"), GroupLevels.Admin));

        var link = await StartUriAsync(factory);
        using var elsewhere = await admin.GetAsync(link, Cancel);
        using var onPublic = new HttpRequestMessage(HttpMethod.Get, new Uri(elsewhere.Headers.Location!.PathAndQuery, UriKind.Relative));
        onPublic.Headers.Host = "portal.example.test";
        using var started = await admin.SendAsync(onPublic, Cancel);

        Assert.Equal("http://portal.example.test" + link.OriginalString.Replace("?", "?onpublic=1&", StringComparison.Ordinal), elsewhere.Headers.Location!.OriginalString);
        Assert.False(elsewhere.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(c => c.StartsWith("homeport_trakt_link=", StringComparison.Ordinal)));
        Assert.Equal("https://trakt.tv/oauth/authorize", started.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Contains(started.Headers.GetValues("Set-Cookie"), c => c.StartsWith("homeport_trakt_link=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_proxy_that_hides_the_public_host_gets_one_redirect_then_the_link_goes_on()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "http://portal.example.test")] };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(TraktSettings.Section, new TraktSettings { ClientId = ClientId }, Cancel);
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(TraktSettings.ClientSecretSecret, ClientSecret, Cancel);
        }

        using var admin = await factory.SignedInClientAsync(await factory.AddUserAsync(CompatCalls.Unique("traktproxy"), GroupLevels.Admin));

        // Every request arrives as localhost, as behind a proxy that rewrites Host: following the redirect lands here again.
        var link = await StartUriAsync(factory);
        using var first = await admin.GetAsync(link, Cancel);
        using var second = await admin.GetAsync(new Uri(first.Headers.Location!.PathAndQuery, UriKind.Relative), Cancel);

        Assert.Equal("http://portal.example.test" + link.OriginalString.Replace("?", "?onpublic=1&", StringComparison.Ordinal), first.Headers.Location!.OriginalString);
        Assert.Equal("https://trakt.tv/oauth/authorize", second.Headers.Location!.GetLeftPart(UriPartial.Path));
        Assert.Contains(second.Headers.GetValues("Set-Cookie"), c => c.StartsWith("homeport_trakt_link=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Someone_with_no_session_on_the_public_host_is_sent_to_sign_in_there_and_back()
    {
        using var factory = new HomePortFactory { Settings = [("HomePort:PublicUrl", "http://portal.example.test")] };
        using var guest = factory.AnonymousClient();

        using var onPublic = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/v2/oauth/trakt", UriKind.Relative));
        onPublic.Headers.Host = "portal.example.test";
        using var signIn = await guest.SendAsync(onPublic, Cancel);
        using var redirected = await guest.GetAsync(new Uri("/api/v2/oauth/trakt?onpublic=1&ticket=abc", UriKind.Relative), Cancel);
        var elsewhere = await CompatCalls.GetAsync(guest, "/api/v2/oauth/trakt");

        const string SignIn = "/signin?rd=%2Fapi%2Fv2%2Foauth%2Ftrakt";
        Assert.Equal((HttpStatusCode.Redirect, SignIn), (signIn.StatusCode, signIn.Headers.Location!.OriginalString));
        Assert.Equal(SignIn + "%3Fticket%3Dabc", redirected.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, elsewhere.Status);
    }

    [Fact]
    public void Expiry_reads_iso_unix_seconds_and_milliseconds()
    {
        Assert.Equal(new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero), TraktFeed.Expiry("2027-03-01T00:00:00Z"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), TraktFeed.Expiry("1800000000"));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), TraktFeed.Expiry("1800000000000"));
        Assert.Null(TraktFeed.Expiry("soon"));
        Assert.Null(TraktFeed.Expiry(""));
    }
}
