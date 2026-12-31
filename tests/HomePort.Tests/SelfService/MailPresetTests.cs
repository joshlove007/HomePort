using HomePort.Web.Mail;

namespace HomePort.Tests.SelfService;

/// <summary>The providers on the Email page (docs/email-and-self-service.md), as their own help pages had them on 2026-12-31.</summary>
public sealed class MailPresetTests
{
    [Theory]
    [InlineData("Gmail", "smtp.gmail.com", 465, "tls", "app password")]
    [InlineData("Microsoft 365", "smtp.office365.com", 587, "starttls", "basic sign-in")]
    [InlineData("Fastmail", "smtp.fastmail.com", 465, "tls", "app password")]
    [InlineData("iCloud Mail", "smtp.mail.me.com", 587, "starttls", "app-specific password")]
    public void A_provider_fills_in_the_server_and_nothing_else(string name, string host, int port, string security, string note)
    {
        var preset = Assert.Single(MailPresets.All, p => p.Name == name);
        var settings = new MailSettings
        {
            Host = "smtp.example.com", Port = 25, Security = MailSettings.SecurityNone, Username = "me", PasswordFile = "file:/run/secrets/mail", FromAddress = "homeport@example.com",
            FromName = "Home", PortalUrl = "https://portal.example.com", UseCustomCertificate = true,
        };

        preset.Fill(settings);

        Assert.Equal((host, port, security, false), (settings.Host, settings.Port, settings.Security, settings.UseCustomCertificate));
        Assert.Equal(("me", "file:/run/secrets/mail", "homeport@example.com", "Home", "https://portal.example.com"),
            (settings.Username, settings.PasswordFile, settings.FromAddress, settings.FromName, settings.PortalUrl));
        Assert.Contains(note, preset.Note, StringComparison.Ordinal);
        Assert.Equal("https", new Uri(preset.Help).Scheme);
        Assert.Same(preset, MailPresets.For($" {host.ToUpperInvariant()}. "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("smtp.example.com")]
    [InlineData("smtp.gmail.com.example.com")]
    public void Another_server_is_no_provider(string? host) => Assert.Null(MailPresets.For(host));
}
