using HomePort.Data;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.SelfService;

/// <summary>Sending reads the mail server and its password together, so a save in between can't pair them up wrong.</summary>
public sealed class MailSnapshotTests : IAsyncDisposable
{
    private const string OldPassword = "Synthetic-old-pass-1";
    private const string NewPassword = "Synthetic-new-pass-2";

    private readonly SaveAfterSectionRead _saveMeanwhile = new();
    private readonly HomePortFactory _factory;

    public MailSnapshotTests() =>
        _factory = new HomePortFactory { TestServices = services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(_saveMeanwhile)) };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_password_saved_while_sending_never_goes_to_the_old_server()
    {
        var (authority, certificate) = FakeSmtpServer.MakeCertificates();
        using (authority)
        using (certificate)
        {
            await using var smtp = new FakeSmtpServer(certificate);
            var options = _factory.Services.GetRequiredService<HomePortOptions>();
            Directory.CreateDirectory(Path.GetDirectoryName(HomepageSetup.CustomCaPath(options))!);
            await File.WriteAllTextAsync(HomepageSetup.CustomCaPath(options), authority.ExportCertificatePem(), Cancel);
            await SaveAsync(smtp.Port, OldPassword);

            // An admin moves email to another server, with its own password, just after the send read the settings.
            _saveMeanwhile.Arm(MailSettings.Section, () => SaveAsync(smtp.Port + 1, NewPassword));
            await using (var scope = _factory.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<Mailer>().SendAsync(new OutgoingMail("someone@example.test", "Hello", "Synthetic"), Cancel);
            }

            await _saveMeanwhile.Saved!;
            Assert.Equal(("mailer@example.test", OldPassword), Assert.Single(smtp.SignIns));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
    }

    private async Task SaveAsync(int port, string password)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<SettingsStore>().SaveAsync(MailSettings.Section, new MailSettings
        {
            Host = "127.0.0.1",
            Port = port,
            Security = MailSettings.SecurityStartTls,
            Username = "mailer@example.test",
            FromAddress = "homeport@example.test",
            UseCustomCertificate = true,
        }, CancellationToken.None);
        await services.GetRequiredService<SecretStore>().SetAsync(MailSettings.PasswordSecret, password, CancellationToken.None);
    }
}
