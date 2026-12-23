using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Health;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomePort.Tests;

/// <summary>HomePort's own operations: health and readiness, the metrics behind their token, credential reminders, the update check.</summary>
public sealed partial class OperationsTests(HomePortFactory factory) : IClassFixture<HomePortFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Liveness_and_readiness_both_answer_healthy_without_details()
    {
        using var client = factory.AnonymousClient();

        foreach (var path in new[] { "/healthz", "/healthz/ready" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task Readiness_fails_when_the_database_doesnt_answer()
    {
        using var folder = new TempDirectory();
        var options = new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={Path.Combine(folder.Path, "empty.db")};Pooling=False").Options;
        await using var db = new HomePortDb(options);

        var result = await new DatabaseReadyCheck(db).CheckHealthAsync(new HealthCheckContext(), Ct);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }

    [Fact]
    public async Task Metrics_need_a_token_with_the_metrics_scope_and_hold_counts_only()
    {
        var (owner, metricsToken) = await TokenAsync(ApiTokenScopes.MetricsRead);
        var (_, configToken) = await TokenAsync(ApiTokenScopes.ConfigRead);
        using var client = factory.AnonymousClient();

        using var anonymous = await client.GetAsync(new Uri("/metrics", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("Bearer", anonymous.Headers.WwwAuthenticate.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await GetMetricsAsync(client, configToken)).StatusCode);

        using var scraped = await GetMetricsAsync(client, metricsToken);
        Assert.Equal(HttpStatusCode.OK, scraped.StatusCode);
        Assert.StartsWith("text/plain", scraped.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
        var text = await scraped.Content.ReadAsStringAsync(Ct);
        Assert.Contains("homeport_ready 1\n", text, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^homeport_users\{state=""active""\} [1-9][0-9]*$", text);
        Assert.Contains("# TYPE homeport_sessions_active gauge", text, StringComparison.Ordinal);
        Assert.DoesNotContain(owner.Username, text, StringComparison.Ordinal);

        // The scope opens /metrics only: on the Organizr-compatible API the token is nobody.
        Assert.False(ApiTokenScopes.Covers([ApiTokenScopes.MetricsRead], "/api/v2/config", "GET", forwardAuth: false));
    }

    [Fact]
    public async Task Due_credentials_are_tokens_about_to_expire_and_year_old_stored_credentials()
    {
        var owner = await factory.AddUserAsync("ops-token-owner", GroupLevels.Admin);
        var now = DateTime.UtcNow;
        await factory.UpdateAsync(async db =>
        {
            db.ApiTokens.AddRange(
                Token(owner, "ops soon", now.AddDays(10)),
                Token(owner, "ops later", now.AddDays(60)),
                Token(owner, "ops revoked", now.AddDays(5), revoked: now),
                // Made to last a few days, and an agent's token: both are meant to end.
                Token(owner, "ops short", now.AddDays(5), created: now.AddDays(-1)),
                Token(owner, "ops agent", now.AddDays(5), kind: ApiToken.KindAgent));
            db.Secrets.AddRange(
                Stored(MailSettings.PasswordSecret, now.AddDays(-400)),
                Stored("homepage.plex.token", now.AddDays(-366)),
                Stored("homepage.plex.machineId", now.AddDays(-500)),
                Stored("homepage.donate.publicKey", now.AddDays(-500)),
                Stored(LdapSettings.BindPasswordSecret, now.AddDays(-30)),
                Stored($"users.{owner.Id}.totpSecret", now.AddDays(-800)),
                Stored(CompatKeys.HashSecret, now.AddDays(-800)),
                // Read from a Docker secret file now: the old row is unused.
                Stored("sso.jellyfin.apiKey", now.AddDays(-400)));
            db.Settings.Add(new SettingsSection { Name = "sso.jellyfin", Json = """{"apiKeyFile":"file:/run/secrets/jellyfin"}""", Updated = now });
            await db.SaveChangesAsync(Ct);
        });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var widgets = scope.ServiceProvider.GetRequiredService<HomepageWidgets>();
        var due = (await CredentialReminders.FindAsync(db, widgets, now, Ct)).Select(d => d.Text).ToList();

        Assert.Contains($"API token \"ops soon\" expires on {now.AddDays(10):yyyy-MM-dd}", due);
        Assert.Contains($"The email (SMTP) password unchanged since {now.AddDays(-400):yyyy-MM-dd}", due);
        Assert.Contains($"The Plex card's token unchanged since {now.AddDays(-366):yyyy-MM-dd}", due);
        Assert.DoesNotContain(due, text => text.Contains("ops later", StringComparison.Ordinal) || text.Contains("ops revoked", StringComparison.Ordinal) ||
            text.Contains("ops short", StringComparison.Ordinal) || text.Contains("ops agent", StringComparison.Ordinal));
        Assert.DoesNotContain(due, text => text.Contains("directory", StringComparison.OrdinalIgnoreCase) || text.Contains("machine", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("public", StringComparison.OrdinalIgnoreCase) || text.Contains("Jellyfin", StringComparison.Ordinal));
        Assert.Equal(3, due.Count);

        // Each is written to the audit log once; the next look finds them reminded already, even after the entries are pruned.
        // Before the first memory, one older audit entry stands for one credential, however many read the same.
        await factory.UpdateAsync(async other =>
        {
            other.ApiTokens.Add(Token(owner, "ops soon", now.AddDays(10)));
            other.AuditLog.Add(new AuditEntry { Time = now.AddDays(-1), Action = CredentialReminders.Action, Detail = $"API token \"ops soon\" expires on {now.AddDays(10):yyyy-MM-dd}" });
            // Already reminded of, and read from a file at the first look.
            other.AuditLog.Add(new AuditEntry { Time = now.AddDays(-1), Action = CredentialReminders.Action, Detail = $"The email (SMTP) password unchanged since {now.AddDays(-400):yyyy-MM-dd}" });
            other.Settings.Add(new SettingsSection { Name = MailSettings.Section, Json = """{"passwordFile":"file:/run/secrets/smtp"}""", Updated = now });
            await other.SaveChangesAsync(Ct);
        });
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        Assert.Equal(2, await CredentialReminders.RemindAsync(db, settings, widgets, now, Ct));
        await db.AuditLog.Where(e => e.Action == CredentialReminders.Action).ExecuteDeleteAsync(Ct);
        Assert.Equal(0, await CredentialReminders.RemindAsync(db, settings, widgets, now.AddHours(12), Ct));

        // Stored again as it was, the password isn't reminded of again.
        await db.Settings.Where(s => s.Name == MailSettings.Section).ExecuteDeleteAsync(Ct);
        Assert.Equal(0, await CredentialReminders.RemindAsync(db, settings, widgets, now.AddHours(20), Ct));

        // A token that reads the same as others gets its own reminder.
        await factory.UpdateAsync(async other =>
        {
            other.ApiTokens.Add(Token(owner, "ops soon", now.AddDays(10)));
            await other.SaveChangesAsync(Ct);
        });
        Assert.Equal(1, await CredentialReminders.RemindAsync(db, settings, widgets, now.AddHours(24), Ct));
        Assert.Equal(1, await db.AuditLog.CountAsync(e => e.Action == CredentialReminders.Action, Ct));
    }

    [Fact]
    public async Task The_overview_shows_stored_credentials_to_admins()
    {
        var admin = await factory.AddUserAsync("ops-overview", GroupLevels.Admin);
        using var client = await factory.SignedInClientAsync(admin);

        var html = await client.GetStringAsync(new Uri("/admin", UriKind.Relative), Ct);

        Assert.Contains("<dt>Stored credentials</dt>", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Package_files_are_sent_compressed()
    {
        using var client = factory.AnonymousClient();
        var page = await client.GetStringAsync(new Uri("/signin", UriKind.Relative), Ct);
        var href = MudBlazorCss().Match(page);
        Assert.True(href.Success, "The sign-in page links MudBlazor's stylesheet.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/" + href.Groups[1].Value.TrimStart('/'), UriKind.Relative));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("gzip", response.Content.Headers.ContentEncoding);
        Assert.True((await response.Content.ReadAsByteArrayAsync(Ct)).Length < 200_000);
    }

    [Theory]
    [InlineData("sha256:old", "2026-12-01T00:00:00Z", "sha256:new", "2026-12-20T00:00:00Z", true)]
    [InlineData("sha256:same", "2026-12-20T00:00:00Z", "sha256:same", "2026-12-20T00:00:00Z", false)]
    [InlineData(null, null, "sha256:new", "2026-12-20T00:00:00Z", false)]
    public async Task The_update_check_compares_this_builds_image_with_latest(string? runningDigest, string? runningDate, string latestDigest, string latestDate, bool newer)
    {
        var hub = new FakeDockerHub();
        hub.Tags["sha-abc1234"] = runningDigest is null ? null : Tag(runningDigest, runningDate!);
        hub.Tags["latest"] = Tag(latestDigest, latestDate);
        var check = Check(hub);

        await check.CheckAsync("sha-abc1234", Ct);

        Assert.Equal(newer, check.Notice is not null);
        Assert.All(hub.Asked, uri => Assert.StartsWith(UpdateCheck.TagsUrl, uri.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_update_check_that_gets_no_answer_keeps_what_the_last_one_found()
    {
        var hub = new FakeDockerHub();
        hub.Tags["sha-abc1234"] = Tag("sha256:old", "2026-12-01T00:00:00Z");
        hub.Tags["latest"] = Tag("sha256:new", "2026-12-20T00:00:00Z");
        var check = Check(hub);
        await check.CheckAsync("sha-abc1234", Ct);

        hub.Failing = true;
        await check.CheckAsync("sha-abc1234", Ct);

        Assert.NotNull(check.Notice);
        Assert.Null(UpdateCheck.RunningTag("n/a"));
        Assert.Null(UpdateCheck.RunningTag("unknown"));
        Assert.Equal("sha-0123abc", UpdateCheck.RunningTag("0123abcdef0123abcdef0123abcdef0123abcdef"));
    }

    private async Task<(User Owner, string Token)> TokenAsync(string scope)
    {
        var owner = await factory.AddUserAsync("ops-" + Guid.NewGuid().ToString("N")[..8], GroupLevels.Admin);
        await using var services = factory.Services.CreateAsyncScope();
        var db = services.ServiceProvider.GetRequiredService<HomePortDb>();
        var (created, error) = await ApiTokenRules.CreateAsync(db, new CurrentUser(owner.Id, owner.Username, owner.GroupId, null), TimeProvider.System,
            "metrics " + Guid.NewGuid().ToString("N")[..6], ApiTokenRules.DefaultDays, [scope], Ct);
        Assert.Null(error);
        return (owner, created!.Token);
    }

    private static async Task<HttpResponseMessage> GetMetricsAsync(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/metrics", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request, Ct);
    }

    private static ApiToken Token(User owner, string name, DateTime expires, DateTime? revoked = null, DateTime? created = null, string kind = ApiToken.KindScript) => new()
    {
        Name = name,
        Kind = kind,
        TokenHash = ApiToken.HashOf(Guid.NewGuid().ToString()),
        Scopes = ApiTokenScopes.ConfigRead,
        UserId = owner.Id,
        Created = created ?? expires.AddDays(-90),
        Expires = expires,
        Revoked = revoked,
    };

    private static Secret Stored(string name, DateTime updated) => new() { Name = name, ProtectedValue = "synthetic-not-a-real-value", Updated = updated };

    private static string Tag(string digest, string date) => $$"""{"name":"x","digest":"{{digest}}","last_updated":"{{date}}"}""";

    private static UpdateCheck Check(FakeDockerHub hub) =>
        new(hub, new HomePortOptions(), TimeProvider.System, NullLogger<UpdateCheck>.Instance);

    [GeneratedRegex(@"href=""([^""]*_content/MudBlazor/MudBlazor\.min[^""]*\.css)""")]
    private static partial Regex MudBlazorCss();

    private sealed class FakeDockerHub : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, string?> Tags { get; } = [];

        public List<Uri> Asked { get; } = [];

        public bool Failing { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!);
            if (Failing)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            var tag = request.RequestUri!.AbsolutePath.Split('/')[^1];
            return Task.FromResult(Tags.GetValueOrDefault(tag) is { } body
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
