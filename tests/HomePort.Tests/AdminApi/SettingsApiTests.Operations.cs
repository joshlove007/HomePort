using System.Net;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.ApiTokens;
using HomePort.Web.Backups;
using HomePort.Web.Mail;
using HomePort.Web.SecurityAlerts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.AdminApi;

// Email, security alerts and backups: their secrets, and what is High risk or asks a person to confirm.
public sealed partial class SettingsApiTests
{
    private const string MailSetUp = """
        {"host":"smtp.example.com","port":587,"security":"starttls","username":"homeport","fromAddress":"homeport@example.com","password":"  spaces stay  "}
        """;

    private const string WebhookSetUp = """
        {"webhookEnabled":true,"webhookUrl":" https://hooks.example.com/made-up/path ","webhookSecret":"a made-up signing secret"}
        """;

    private static readonly string[] Everything = [AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.SecretsWrite, AgentScopes.AdminHigh];

    [Fact]
    public async Task The_mail_password_is_set_and_removed_but_never_read()
    {
        var token = await TokenAsync(GroupLevels.Admin, Everything);
        var (_, etag) = await GetAsync("mail", token);

        using var saved = await PatchAsync("mail", token, MailSetUp, etag);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.DoesNotContain("spaces stay", await saved.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        Assert.Equal("  spaces stay  ", await SecretAsync(MailSettings.PasswordSecret));
        var (view, second) = await GetAsync("mail", token);
        Assert.True(view.GetProperty("passwordSet").GetBoolean());
        Assert.False(view.TryGetProperty("password", out _));
        Assert.False(view.TryGetProperty("secretsSet", out _));

        // Only the password: a change too, so an ETag from before it is old.
        using var other = await PatchAsync("mail", token, """{"password":"another made-up one"}""", second);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal("another made-up one", await SecretAsync(MailSettings.PasswordSecret));
        using var stale = await PatchAsync("mail", token, """{"fromName":"Home"}""", second);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        using var none = await PatchAsync("mail", token, """{"password":null}""", other.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, none.StatusCode);
        using var removed = await PatchAsync("mail", token, """{"password":"","username":""}""", other.Headers.ETag!.ToString());
        Assert.False((await ReadAsync(removed)).GetProperty("passwordSet").GetBoolean());
        Assert.Null(await SecretAsync(MailSettings.PasswordSecret));

        var audit = await _factory.AuditAsync("mail.update");
        Assert.Equal(["Email settings: password changed", "Email settings: username, password removed"], audit.Select(entry => entry.Detail).Where(d => !d!.Contains("host", StringComparison.Ordinal)).Order());
        Assert.DoesNotContain(audit, entry => entry.Detail!.Contains("spaces", StringComparison.Ordinal) || entry.Detail.Contains("made-up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Alert_secrets_are_trimmed_and_never_read()
    {
        var token = await TokenAsync(GroupLevels.Admin, Everything);
        var (_, etag) = await GetAsync("security-alerts", token);

        using var saved = await PatchAsync("security-alerts", token, WebhookSetUp, etag);

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var text = await saved.Content.ReadAsStringAsync(Cancel);
        Assert.DoesNotContain("made-up", text, StringComparison.Ordinal);
        var view = JsonElement.Parse(text);
        Assert.Equal(("hooks.example.com", true, true, false),
            (view.GetProperty("webhookHost").GetString(), view.GetProperty("webhookUrlSet").GetBoolean(), view.GetProperty("webhookSecretSet").GetBoolean(), view.GetProperty("ntfyTopicSet").GetBoolean()));
        Assert.Equal("https://hooks.example.com/made-up/path", await SecretAsync(SecurityAlertSettings.WebhookUrlName));
        Assert.DoesNotContain(await _factory.AuditAsync("alerts.settings"), entry => entry.Detail!.Contains("made-up", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("mail", """{"password":"made-up"}""")]
    [InlineData("security-alerts", """{"webhookEnabled":true,"webhookUrl":"https://hooks.example.com/x"}""")]
    [InlineData("security-alerts", """{"ntfyEnabled":true,"ntfyTopic":"made-up"}""")]
    public async Task A_token_needs_its_own_scope_to_set_a_secret(string area, string body)
    {
        var token = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.AdminHigh);
        var (_, etag) = await GetAsync(area, token);

        using var refused = await PatchAsync(area, token, body, etag);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("auth.scope", (await ReadAsync(refused)).GetProperty("code").GetString());
        Assert.Equal(etag, (await GetAsync(area, token)).ETag);
    }

    [Theory]
    [InlineData("mail", """{"host":"smtp.example.net"}""")]
    [InlineData("mail", """{"portalUrl":"https://other.example.com"}""")]
    [InlineData("mail", """{"password":"another made-up one"}""")]
    [InlineData("mail", """{"fromAddress":"other@example.com"}""")]
    [InlineData("security-alerts", """{"webhookEnabled":false}""")]
    [InlineData("security-alerts", """{"newAdmin":false}""")]
    [InlineData("security-alerts", """{"webhookUrl":"https://other.example.com/x","webhookSecret":"another made-up secret"}""")]
    [InlineData("security-alerts", """{"webhookUrl":"https://hooks.example.com/made-up/path"}""")]
    [InlineData("security-alerts", """{"webhookSecret":"a made-up signing secret"}""")]
    [InlineData("security-alerts", """{"webhookAllowLan":true}""")]
    [InlineData("security-alerts", """{"ntfyEnabled":true,"ntfyTopic":"made-up"}""")]
    [InlineData("backups", """{"schedule":"off"}""")]
    [InlineData("backups", """{"keepLast":1}""")]
    public async Task What_asks_a_person_is_high_risk_for_a_token(string area, string body)
    {
        var high = await TokenAsync(GroupLevels.Admin, Everything);
        foreach (var (setUp, first) in new[] { ("mail", MailSetUp), ("security-alerts", WebhookSetUp), ("backups", """{"schedule":"daily","keepLast":14}""") })
        {
            using var ready = await PatchAsync(setUp, high, first, (await GetAsync(setUp, high)).ETag);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }

        var normal = await TokenAsync(GroupLevels.Admin, AgentScopes.Read, AgentScopes.ConfigApply, AgentScopes.SecretsWrite);
        var (_, etag) = await GetAsync(area, normal);
        if (area == "mail" && body.Contains("host", StringComparison.Ordinal))
        {
            // Another server only gets the password when it's sent again.
            body = """{"host":"smtp.example.net","password":"typed again"}""";
        }

        using var refused = await PatchAsync(area, normal, body, etag);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("auth.high-risk", (await ReadAsync(refused)).GetProperty("code").GetString());
        Assert.Equal(etag, (await GetAsync(area, normal)).ETag);

        using var allowed = await PatchAsync(area, high, body, etag);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Theory]
    [InlineData("mail", """{"port":0}""", "port")]
    [InlineData("mail", """{"security":"ssl"}""", "security")]
    [InlineData("mail", """{"host":"smtp.example.com","fromAddress":"nobody"}""", "fromAddress")]
    [InlineData("mail", """{"portalUrl":"homeport"}""", "portalUrl")]
    [InlineData("mail", """{"passwordSet":true}""", "passwordSet")]
    [InlineData("security-alerts", """{"failedSignInCount":1}""", "failedSignInCount")]
    [InlineData("security-alerts", """{"emailEnabled":true}""", "emailUserIds")]
    [InlineData("security-alerts", """{"emailEnabled":true,"emailUserIds":[987654]}""", "emailUserIds")]
    [InlineData("security-alerts", """{"emailUserIds":[1]}""", "emailUserIds")]
    [InlineData("security-alerts", """{"webhookEnabled":true}""", "webhookUrl")]
    [InlineData("security-alerts", """{"webhookUrl":"https://hooks.example.com/x"}""", "webhookUrl")]
    [InlineData("security-alerts", """{"webhookHost":"hooks.example.com"}""", "webhookHost")]
    [InlineData("security-alerts", """{"ntfyEnabled":true,"ntfyTopic":"not a topic"}""", "ntfyTopic")]
    [InlineData("security-alerts", """{"ntfyServer":"https://ntfy.example.com"}""", "ntfyServer")]
    [InlineData("security-alerts", """{"ntfyToken":null}""", "ntfyToken")]
    [InlineData("backups", """{"schedule":"hourly"}""", "schedule")]
    [InlineData("backups", """{"keepLast":1001}""", "keepLast")]
    public async Task What_cant_be_saved_is_named(string area, string body, string field)
    {
        var token = await TokenAsync(GroupLevels.Admin, Everything);
        var (_, etag) = await GetAsync(area, token);

        using var refused = await PatchAsync(area, token, body, etag);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal(field, Assert.Single((await ReadAsync(refused)).GetProperty("errors").EnumerateObject()).Name);
        Assert.Equal(etag, (await GetAsync(area, token)).ETag);
    }

    [Fact]
    public async Task Only_a_person_says_which_file_the_mail_password_is_read_from()
    {
        await SaveRawAsync(MailSettings.Section, """{"passwordFile":"file:/run/secrets/mail"}""");
        var token = await TokenAsync(GroupLevels.Admin, Everything);
        var (_, etag) = await GetAsync("mail", token);

        using var refused = await PatchAsync("mail", token, """{"passwordFile":"file:/run/secrets/other"}""", etag);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("auth.not-for-tokens", (await ReadAsync(refused)).GetProperty("code").GetString());
        using var same = await PatchAsync("mail", token, """{"passwordFile":"file:/run/secrets/mail","fromName":"Home"}""", etag);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        using var emptied = await PatchAsync("mail", token, """{"passwordFile":""}""", same.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.OK, emptied.StatusCode);
    }

    [Fact]
    public async Task An_address_with_a_login_in_it_is_shown_without_it()
    {
        await SaveRawAsync(MailSettings.Section, """{"portalUrl":"https://someone:hidden@homeport.example.com/"}""");
        var token = await TokenAsync(GroupLevels.Admin, Everything);
        var (view, _) = await GetAsync("mail", token);

        Assert.Equal("https://homeport.example.com/", view.GetProperty("portalUrl").GetString());
        Assert.DoesNotContain("hidden", view.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mail")]
    [InlineData("security-alerts")]
    [InlineData("backups")]
    public async Task Only_admins_read_and_change_them(string area)
    {
        var user = await _factory.AddUserAsync("settings-co-admin-2", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(user);
        using var read = await client.GetAsync(Url(area), Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Patch, Url(area)) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        await AntiforgeryAsync(client, request);
        using var change = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, change.StatusCode);
    }

    [Fact]
    public async Task A_person_confirms_the_same_changes_as_on_the_pages()
    {
        const string Password = "correct horse battery";
        var user = await _factory.AddUserAsync("settings-mail", GroupLevels.Admin);
        await _factory.UpdateAsync(async db =>
        {
            var row = await db.Users.SingleAsync(u => u.Id == user.Id, Cancel);
            row.PasswordHash = HomePort.Web.Auth.LocalPasswords.Hash(row, Password);
            await db.SaveChangesAsync(Cancel);
        });
        using var client = await _factory.SignedInClientAsync(user);

        async Task<(HttpStatusCode Status, string? Code)> ChangeAsync(string area, string body)
        {
            using var read = await client.GetAsync(Url(area), Cancel);
            using var request = new HttpRequestMessage(HttpMethod.Patch, Url(area)) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.ToString());
            await AntiforgeryAsync(client, request);
            using var response = await client.SendAsync(request, Cancel);
            return (response.StatusCode, (await ReadAsync(response)) is var answer && answer.TryGetProperty("code", out var code) ? code.GetString() : null);
        }

        // These don't ask.
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync("mail", """{"fromName":"Home"}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync("security-alerts", """{"failedSignInCount":3}""")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync("backups", """{"schedule":"off"}""")).Status);

        // These do.
        Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), await ChangeAsync("mail", MailSetUp));
        Assert.Null(await SecretAsync(MailSettings.PasswordSecret));
        Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), await ChangeAsync("security-alerts", WebhookSetUp));
        Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync("security-alerts", $$"""{{WebhookSetUp.Trim()[..^1]}},"currentPassword":"{{Password}}"}"""));

        // The password counts for the setting's hours, also for another area, and then they ask again.
        Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync("mail", MailSetUp));
        await Confirmed.HoursAreOverAsync(_factory.Services, user.Id, Cancel);
        Assert.Equal((HttpStatusCode.Forbidden, "stepup.confirm"), await ChangeAsync("security-alerts", """{"webhookEnabled":false}"""));
        Assert.Equal((HttpStatusCode.Forbidden, "stepup.password"), await ChangeAsync("security-alerts", """{"webhookEnabled":false,"currentPassword":"wrong"}"""));
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync("security-alerts", $$"""{"webhookEnabled":false,"currentPassword":"{{Password}}"}""")).Status);
        Assert.DoesNotContain(await _factory.AuditAsync("alerts.settings"), entry => entry.Detail!.Contains(Password, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_answer_and_the_audit_log_are_the_same_whatever_secret_is_stored()
    {
        var high = await TokenAsync(GroupLevels.Admin, Everything);
        using var ready = await PatchAsync("security-alerts", high, WebhookSetUp, (await GetAsync("security-alerts", high)).ETag);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var known = (await _factory.AuditAsync("alerts.settings")).Count;

        async Task<string> SendAsync(string path)
        {
            var (_, etag) = await GetAsync("security-alerts", high);
            using var saved = await PatchAsync("security-alerts", high, $$"""{"webhookUrl":"https://hooks.example.com/{{path}}"}""", etag);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.NotEqual(etag, saved.Headers.ETag!.ToString());
            return await saved.Content.ReadAsStringAsync(Cancel);
        }

        Assert.Equal(await SendAsync("made-up/path"), await SendAsync("another"));

        var audit = (await _factory.AuditAsync("alerts.settings")).Select(entry => entry.Detail).ToList();
        Assert.Equal(known + 2, audit.Count);
        Assert.Equal(2, audit.Count(detail => detail!.StartsWith("Changed: nothing changed.", StringComparison.Ordinal) && detail.Contains("webhook address changed", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_is_stored_when_is_an_unknown_field(bool read)
    {
        var reader = await TokenAsync(GroupLevels.Admin, Everything);
        using var ready = await PatchAsync("security-alerts", reader, WebhookSetUp, (await GetAsync("security-alerts", reader)).ETag);
        var token = await TokenAsync(GroupLevels.Admin, [AgentScopes.ConfigApply, AgentScopes.SecretsWrite, .. read ? new[] { AgentScopes.Read } : []]);

        foreach (var area in new[] { "mail", "security-alerts" })
        {
            using var refused = await PatchAsync(area, token, """{"secretsSet":{}}""", (await GetAsync(area, reader)).ETag);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.DoesNotContain("securityAlerts.", await refused.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("mail", MailSettings.Section, """{"host":null}""", """{"fromName":"Home"}""")]
    [InlineData("security-alerts", SecurityAlertSettings.Section, """{"email":null}""", """{"newDevice":true}""")]
    [InlineData("security-alerts", SecurityAlertSettings.Section, """{"ntfy":{"server":null}}""", """{"newDevice":true}""")]
    [InlineData("backups", "backups", """{"schedule":null}""", """{"keepLast":20}""")]
    [InlineData("profile-pictures", "avatars", """{"cronSchedule":null}""", """{"overwrite":true}""")]
    public async Task A_null_in_what_is_saved_is_unreadable(string area, string section, string json, string body)
    {
        await SaveRawAsync(section, json);
        var token = await TokenAsync(GroupLevels.Admin, Everything);

        using var read = await SendAsync(HttpMethod.Get, area, token);
        using var change = await PatchAsync(area, token, body, "\"any\"");

        foreach (var response in new[] { read, change })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal("settings.unreadable", (await ReadAsync(response)).GetProperty("code").GetString());
        }

        Assert.Equal(json, await RawAsync(section));
    }

    [Theory]
    [InlineData("weekly", 14, "daily", 14, true)]
    [InlineData("weekly", 4, "daily", 27, true)]
    [InlineData("weekly", 4, "daily", 28, false)]
    [InlineData("weekly", 0, "daily", 1000, true)]
    [InlineData("daily", 14, "weekly", 14, true)]
    [InlineData("daily", 14, "weekly", 0, true)]
    [InlineData("daily", 14, "daily", 13, true)]
    [InlineData("daily", 14, "off", 14, true)]
    [InlineData("weekly", 14, "daily", 0, false)]
    [InlineData("off", 14, "daily", 14, false)]
    [InlineData("daily", 14, "daily", 14, false)]
    public void Fewer_backups_or_a_shorter_history_is_less(string schedule, int keep, string nextSchedule, int nextKeep, bool less) =>
        Assert.Equal(less, new BackupSettings { Schedule = nextSchedule, KeepLast = nextKeep }.KeepsLessThan(new BackupSettings { Schedule = schedule, KeepLast = keep }));

    private async Task<string?> SecretAsync(string name)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SecretStore>().GetAsync(name, Cancel);
    }
}
