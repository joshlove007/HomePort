using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// The looks for security events while settings can't be read. Each test has a HomePort of its own: the alerts' switches, what they held
/// back and where they got to are kept between looks.
/// </summary>
public sealed class SecurityAlertsUnreadableTests : IDisposable
{
    private readonly SecurityAlertsFixture _fixture = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _fixture.Dispose();

    /// <summary>Settings nobody can read stop no alert, and what they're repaired to is compared with what was there before.</summary>
    [Theory]
    [InlineData("{damaged")]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"hosts":7}""")]
    public async Task A_look_goes_on_while_the_directory_settings_cant_be_read(string damaged)
    {
        await StoreAsync(LdapSettings.Section, Directory("ldaps"));
        await ScanAsync();
        var admin = await _fixture.Factory.AddUserAsync("alerts-damaged", GroupLevels.Admin);
        await ScanAsync();
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.AuditLog.Add(new AuditEntry { Time = _fixture.Clock.GetUtcNow().UtcDateTime, UserId = admin.Id, Username = admin.Username, Action = "user.2fa.off" });
            await db.SaveChangesAsync(Ct);
        });
        await StoreAsync(LdapSettings.Section, damaged);

        var alerts = await ScanAsync();
        Assert.Single(alerts, a => a.Account == admin.Username);
        Assert.DoesNotContain(alerts, a => IsTls(a, LdapSettings.Section));

        await StoreAsync(LdapSettings.Section, Directory("ldap"));
        Assert.Single(await ScanAsync(), a => IsTls(a, LdapSettings.Section));
    }

    public static TheoryData<string, string, string, string> Connections() => new()
    {
        { LdapSettings.Section, Directory("ldaps"), """{"mode":"both","hosts":["ldap://dc.example.test"],"verifyCertificate":"perhaps"}""", Directory("ldap") },
        { JellyfinSsoSettings.Section, App(new JellyfinSsoSettings { Url = "https://app.example.test" }), """{"url":7}""", App(new JellyfinSsoSettings { Url = "http://app.example.test" }) },
        { JellyfinSsoSettings.Section, App(new JellyfinSsoSettings { Url = "https://app.example.test" }), """{"url":"http://app.example.test","enabled":null}""", App(new JellyfinSsoSettings { Url = "http://app.example.test" }) },
        { SeerrSsoSettings.Section, App(new SeerrSsoSettings { Url = "https://app.example.test" }), """{"url":[null]}""", App(new SeerrSsoSettings { Url = "http://app.example.test" }) },
    };

    /// <summary>What can't be read is no connection, so it isn't what the next one is compared with, in one go or with a restart between.</summary>
    [Theory]
    [MemberData(nameof(Connections))]
    public async Task A_weaker_connection_is_told_after_settings_that_couldnt_be_read(string section, string strong, string damaged, string weak)
    {
        await StoreAsync(section, strong);
        await ScanAsync();
        await StoreAsync(section, damaged);
        Assert.DoesNotContain(await ScanAsync(), a => IsTls(a, section));
        Assert.DoesNotContain(await ScanAsync(), a => IsTls(a, section));

        await StoreAsync(section, weak);
        Assert.Single(await ScanAsync(), a => IsTls(a, section));
        Assert.DoesNotContain(await ScanAsync(), a => IsTls(a, section));
    }

    /// <summary>The first look found them damaged: then there's nothing to compare with until they can be read.</summary>
    [Theory]
    [MemberData(nameof(Connections))]
    public async Task Settings_that_cant_be_read_at_the_first_look_are_no_starting_point(string section, string strong, string damaged, string weak)
    {
        await StoreAsync(section, damaged);
        await ScanAsync();
        Assert.DoesNotContain(section, SecurityAlertState.Load(Path.Combine(_fixture.Factory.DataPath, SecurityAlertState.FileName))!.Tls.Keys);

        await StoreAsync(section, strong);
        Assert.DoesNotContain(await ScanAsync(), a => IsTls(a, section));
        await StoreAsync(section, weak);
        Assert.Single(await ScanAsync(), a => IsTls(a, section));
    }

    private static string Directory(string scheme) => JsonSerializer.Serialize(new LdapSettings { Hosts = [$"{scheme}://dc.example.test"] }, JsonSerializerOptions.Web);

    private static string App<T>(T settings) => JsonSerializer.Serialize(settings, JsonSerializerOptions.Web);

    private static bool IsTls(SecurityAlert alert, string section) => alert.Title == AuditAlerts.TlsWeakened(TlsChanges.Label(section), default, section).Title;

    private Task<IReadOnlyList<SecurityAlert>> ScanAsync() => _fixture.Factory.Services.GetRequiredService<SecurityAlertWatcher>().ScanAsync(Ct);

    private Task StoreAsync(string section, string json) => _fixture.Factory.UpdateAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == section).ExecuteDeleteAsync(Ct);
        db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
    });
}
