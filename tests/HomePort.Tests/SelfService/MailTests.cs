using System.Net;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Mail;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.SelfService;

/// <summary>The email settings: the test email, TLS and its certificate check, signing in to the server, the write-only password.</summary>
public sealed class MailTests : IClassFixture<SelfServiceFixture>
{
    private const string SmtpPassword = "Synthetic-smtp-pass-7";

    private readonly SelfServiceFixture _fixture;

    public MailTests(SelfServiceFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_test_email_arrives_is_audited_and_is_limited_per_admin()
    {
        await _fixture.UseMailAsync();
        var admin = await SignedInAdminAsync("mail-tester");

        var (sent, message) = await SendTestAsync(admin, "inbox@example.test");

        Assert.True(sent, message);
        var mail = await _fixture.Smtp.WaitForAsync(m => m.To == "inbox@example.test");
        Assert.Equal("HomePort test email", mail.Subject);
        Assert.Equal("homeport@example.test", mail.From);
        Assert.Contains("mail-tester", mail.Body, StringComparison.Ordinal);
        Assert.Contains(await _fixture.AuditAsync("mail.test"), a => a.UserId == admin.Id && a.Detail == "Test email sent to i***@example.test");

        for (var i = 1; i < MailAdmin.TestsPerWindow; i++)
        {
            Assert.True((await SendTestAsync(admin, "inbox@example.test")).Sent);
        }

        Assert.Equal((false, MailAdmin.TooManyTests), await SendTestAsync(admin, "inbox@example.test"));
    }

    [Fact]
    public async Task Only_admins_send_test_emails()
    {
        await _fixture.UseMailAsync();
        var coAdmin = await SignedInAdminAsync("mail-coadmin", GroupLevels.CoAdmin);

        Assert.Equal((false, MailAdmin.AdminOnly), await SendTestAsync(coAdmin, "inbox@example.test"));
        var error = await _fixture.Signin.WithScopeAsync(services => MailAdmin.SaveAsync(Confirmed.Call(services, coAdmin), new MailSettings(), null, Cancel));
        Assert.Equal(StatusCodes.Status403Forbidden, error!.Status);
    }

    [Fact]
    public async Task Certificates_are_checked_by_default_and_a_server_signed_by_the_uploaded_CA_works_with_a_password()
    {
        var (authority, certificate) = FakeSmtpServer.MakeCertificates();
        using (authority)
        using (certificate)
        {
            await using var startTls = new FakeSmtpServer(certificate) { Credentials = ("mailer@example.test", SmtpPassword) };
            await using var implicitTls = new FakeSmtpServer(certificate, implicitTls: true) { Credentials = ("mailer@example.test", SmtpPassword), LoginOnly = true };
            var admin = await SignedInAdminAsync("mail-tls");
            await SaveAsync(admin, Settings(startTls.Port, MailSettings.SecurityStartTls, customCa: false), SmtpPassword);

            var (sent, refused) = await SendTestAsync(admin, "tls@example.test");

            Assert.False(sent);
            Assert.Equal(new MailException(MailFailure.Certificate).Message, refused);
            Assert.Empty(startTls.SignIns);
            Assert.Contains(await _fixture.AuditAsync("mail.test.failed"), a => a.UserId == admin.Id);

            var options = _fixture.Factory.Services.GetRequiredService<HomePortOptions>();
            Directory.CreateDirectory(Path.GetDirectoryName(HomepageSetup.CustomCaPath(options))!);
            await File.WriteAllTextAsync(HomepageSetup.CustomCaPath(options), authority.ExportCertificatePem(), Cancel);
            try
            {
                await SaveAsync(admin, Settings(startTls.Port, MailSettings.SecurityStartTls, customCa: true), SmtpPassword);
                Assert.True((await SendTestAsync(admin, "tls@example.test")).Sent);
                await startTls.WaitForAsync(m => m.To == "tls@example.test");
                Assert.Equal(("mailer@example.test", SmtpPassword), Assert.Single(startTls.SignIns));

                await SaveAsync(admin, Settings(implicitTls.Port, MailSettings.SecurityTls, customCa: true), SmtpPassword);
                Assert.True((await SendTestAsync(admin, "implicit@example.test")).Sent);
                await implicitTls.WaitForAsync(m => m.To == "implicit@example.test");

                await SaveAsync(admin, Settings(implicitTls.Port, MailSettings.SecurityTls, customCa: true), "Wrong-password-8");
                var (wrongSent, wrong) = await SendTestAsync(admin, "implicit@example.test");
                Assert.False(wrongSent);
                Assert.Equal(new MailException(MailFailure.SignInRefused, 535).Message, wrong);
            }
            finally
            {
                File.Delete(HomepageSetup.CustomCaPath(options));
            }

            Assert.DoesNotContain(_fixture.Factory.Logs.Entries, entry => entry.Message.Contains(SmtpPassword, StringComparison.Ordinal));
            Assert.DoesNotContain(await AllAuditAsync(), a => (a.Detail ?? string.Empty).Contains(SmtpPassword, StringComparison.Ordinal));
        }
    }

    /// <summary>Whatever asks for it, a kind of connection HomePort doesn't know never becomes one without TLS.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("STARTTLS")]
    [InlineData("tls ")]
    [InlineData("ssl")]
    [InlineData("None")]
    public async Task An_unknown_kind_of_connection_is_refused_before_connecting(string? security)
    {
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        var port = ((System.Net.IPEndPoint)server.LocalEndpoint).Port;
        foreach (var user in new[] { "mailer@example.test", null })
        {
            var target = new SmtpTarget("127.0.0.1", port, security!, user, user is null ? null : SmtpPassword, "homeport@example.test", "HomePort");
            var refused = await Assert.ThrowsAsync<MailException>(() =>
                SmtpConnection.SendAsync(target, new OutgoingMail("inbox@example.test", "Hello", "Body"), TimeProvider.System, Cancel));
            Assert.Equal(MailFailure.UnknownSecurity, refused.Failure);
        }

        Assert.False(server.Pending());
        var json = System.Text.Json.JsonSerializer.Serialize(new { host = "127.0.0.1", port, security, username = "mailer@example.test", fromAddress = "homeport@example.test" });
        Assert.False(HomePort.Web.Backups.SettingsCheck.CanBeRead(MailSettings.Section, json));
    }

    [Fact]
    public async Task The_mail_password_is_write_only_and_never_sent_unencrypted()
    {
        var admin = await SignedInAdminAsync("mail-secret");
        await SaveAsync(admin, Settings(2525, MailSettings.SecurityStartTls, customCa: false), SmtpPassword);

        var (json, stored) = await _fixture.Signin.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            var section = await db.Settings.AsNoTracking().SingleAsync(s => s.Name == MailSettings.Section, Cancel);
            var secret = await db.Secrets.AsNoTracking().SingleAsync(s => s.Name == MailSettings.PasswordSecret, Cancel);
            return (section.Json, secret.ProtectedValue);
        });
        Assert.DoesNotContain(SmtpPassword, json, StringComparison.Ordinal);
        Assert.DoesNotContain(SmtpPassword, stored, StringComparison.Ordinal);
        using var client = await _fixture.Factory.SignedInClientAsync(await _fixture.Signin.ReloadAsync(admin.Id!.Value));
        Assert.DoesNotContain(SmtpPassword, await client.GetStringAsync(new Uri("/api/v2/config", UriKind.Relative), Cancel), StringComparison.Ordinal);

        // The mask keeps it, empty removes it.
        await SaveAsync(admin, Settings(2525, MailSettings.SecurityStartTls, customCa: false), SecretStore.Masked);
        Assert.Equal(SmtpPassword, await SecretAsync());
        await SaveAsync(admin, Settings(2525, MailSettings.SecurityStartTls, customCa: false), string.Empty);
        Assert.Null(await SecretAsync());

        var unencrypted = await _fixture.Signin.WithScopeAsync(services =>
            MailAdmin.SaveAsync(Confirmed.Call(services, admin), Settings(25, MailSettings.SecurityNone, customCa: false), SmtpPassword, Cancel));
        Assert.Contains("unencrypted", unencrypted!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_stored_password_only_goes_to_the_server_it_was_saved_for()
    {
        var admin = await SignedInAdminAsync("mail-binding");
        var saved = Settings(2525, MailSettings.SecurityStartTls, customCa: false);
        await SaveAsync(admin, saved, SmtpPassword);

        MailSettings Changed(Action<MailSettings> change)
        {
            var next = Settings(2525, MailSettings.SecurityStartTls, customCa: false);
            change(next);
            return next;
        }

        foreach (var moved in new[]
        {
            Changed(s => s.Host = "smtp.elsewhere.example.test"),
            Changed(s => s.Port = 465),
            Changed(s => s.Security = MailSettings.SecurityTls),
            Changed(s => s.UseCustomCertificate = true),
        })
        {
            Assert.Equal(MailAdmin.ReenterPassword, (await TrySaveAsync(admin, moved, SecretStore.Masked))!.Message);
            Assert.Equal(MailAdmin.ReenterPassword, (await TrySaveAsync(admin, moved, null))!.Message);
        }

        Assert.Equal(SmtpPassword, await SecretAsync());
        Assert.Equal("127.0.0.1", (await SavedAsync()).Host);
        // Same server: the mask keeps it. Another server: typing it again (or clearing it) is fine.
        await SaveAsync(admin, Changed(s => s.Username = "other@example.test"), SecretStore.Masked);
        await SaveAsync(admin, Changed(s => s.Host = "smtp.elsewhere.example.test"), "Typed-again-1");
        await SaveAsync(admin, Settings(2525, MailSettings.SecurityStartTls, customCa: false), string.Empty);
        Assert.Null(await SecretAsync());

        // A password read from a file is bound the same way: the reference has to be cleared and set again.
        var passwordFile = "file:" + Path.Combine(_fixture.Factory.SecretFilesPath, "smtp_password");
        var withFile = Changed(s => s.PasswordFile = passwordFile);
        await SaveAsync(admin, withFile, string.Empty);
        var fileMoved = Changed(s =>
        {
            s.PasswordFile = passwordFile;
            s.Host = "smtp.elsewhere.example.test";
        });
        Assert.Equal(MailAdmin.ReenterPasswordFile, (await TrySaveAsync(admin, fileMoved, string.Empty))!.Message);
        Assert.Equal("127.0.0.1", (await SavedAsync()).Host);
        await SaveAsync(admin, Changed(s => s.Host = "smtp.elsewhere.example.test"), string.Empty);
        await SaveAsync(admin, fileMoved, string.Empty);
    }

    [Fact]
    public async Task An_accepted_email_counts_as_sent_even_when_the_server_never_says_goodbye()
    {
        // The goodbye's own deadline runs on this clock and is the only timer the connection makes, so the test decides
        // when it passes instead of waiting it out.
        var timers = new ManualTimers();
        var target = new SmtpTarget("127.0.0.1", _fixture.Smtp.Port, MailSettings.SecurityNone, null, null, "homeport@example.test", "HomePort");
        _fixture.Smtp.SilentQuit = true;
        try
        {
            var sending = SmtpConnection.SendAsync(target, new OutgoingMail("slow-goodbye@example.test", "Hello", "Body"), timers, Cancel);
            await _fixture.Smtp.WaitForAsync(m => m.To == "slow-goodbye@example.test");
            await timers.WaitForTimersAsync(1, Cancel);

            // The server took the email and never answers QUIT: still waiting for the goodbye, until its deadline passes.
            Assert.False(sending.IsCompleted);
            timers.FireAll();
            // Completing without an exception is what counts as sent. The limit only turns a hang into a failure.
            await sending.WaitAsync(TimeSpan.FromMinutes(2), Cancel);
        }
        finally
        {
            _fixture.Smtp.SilentQuit = false;
        }
    }

    [Fact]
    public void Header_values_cannot_add_headers()
    {
        var text = MailText.Build("homeport@example.test", "Home\r\nBcc: evil@example.test", new OutgoingMail("to@example.test", "Hi\r\nBcc: evil@example.test", "Body"), DateTimeOffset.UnixEpoch);

        Assert.DoesNotContain("\r\nBcc:", text, StringComparison.Ordinal);
        Assert.Contains("Subject: HiBcc: evil@example.test\r\n", text, StringComparison.Ordinal);
        Assert.False(MailAddresses.IsUsable("to@example.test>\r\nRCPT TO:<evil@example.test"));
        Assert.False(MailAddresses.IsUsable("someone@placeholder.eml"));
    }

    private static MailSettings Settings(int port, string security, bool customCa) => new()
    {
        Host = "127.0.0.1",
        Port = port,
        Security = security,
        Username = "mailer@example.test",
        FromAddress = "homeport@example.test",
        PortalUrl = SelfServiceFixture.PortalUrl,
        UseCustomCertificate = customCa,
    };

    private async Task<CurrentUser> SignedInAdminAsync(string username, int groupId = GroupLevels.Admin)
    {
        var user = await _fixture.AddUserAsync(username, "Admin-pass-1", groupId, email: $"{username}@example.test");
        // A real session, which every admin action checks again.
        var sessionId = await _fixture.Signin.WithScopeAsync(async services =>
        {
            var db = services.GetRequiredService<HomePortDb>();
            var session = new Session { Id = Guid.NewGuid().ToString("N"), UserId = user.Id, Created = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1), LastSeen = DateTime.UtcNow };
            db.Sessions.Add(session);
            await db.SaveChangesAsync(Cancel);
            return session.Id;
        });
        return new CurrentUser(user.Id, user.Username, groupId, sessionId);
    }

    private async Task SaveAsync(CurrentUser admin, MailSettings settings, string? password) =>
        Assert.Null(await TrySaveAsync(admin, settings, password));

    private Task<AdminError?> TrySaveAsync(CurrentUser admin, MailSettings settings, string? password) =>
        _fixture.Signin.WithScopeAsync(services => MailAdmin.SaveAsync(Confirmed.Call(services, admin), settings, password, Cancel));

    private Task<MailSettings> SavedAsync() =>
        _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<SettingsStore>().GetAsync<MailSettings>(MailSettings.Section, Cancel));

    private Task<(bool Sent, string Message)> SendTestAsync(CurrentUser admin, string to) =>
        MailAdmin.SendTestAsync(_fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), admin, to, Cancel);

    private Task<string?> SecretAsync() =>
        _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<SecretStore>().GetAsync(MailSettings.PasswordSecret, Cancel));

    private Task<List<AuditEntry>> AllAuditAsync() =>
        _fixture.Signin.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking().ToListAsync(Cancel));
}
