using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Tests.SelfService;
using HomePort.Web.Auth;
using HomePort.Web.Mail;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>Recovery codes on Account > Security: how many are left, and new ones for whoever has the authenticator app.</summary>
public sealed partial class RecoveryCodesTests : IDisposable
{
    private static readonly Uri Page = new("/account/security?homeport-2fa=1", UriKind.Relative);

    private readonly OidcTestApp _test = new();
    private readonly string _secret = Totp.NewSecret();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _test.Dispose();

    [Fact]
    public async Task New_ones_take_a_code_from_the_app_and_replace_the_old_ones_at_once()
    {
        await using var smtp = new FakeSmtpServer();
        await SendMailToAsync(smtp);
        var user = await AddAsync("abcde-fghjk", "bcdef-ghjkm");
        using var client = await _test.SignedInClientAsync(user);
        Assert.Contains("2 recovery codes left.", await client.GetStringAsync(Page, Ct), StringComparison.Ordinal);

        // Not with a recovery code, which stays good, nor with nothing.
        foreach (var (typed, answer) in new[] { ("abcde-fghjk", "Use the current code from your authenticator app"), (string.Empty, "Confirm it&#x27;s you") })
        {
            var refused = await RenewAsync(client, typed);
            Assert.Contains(answer, refused, StringComparison.Ordinal);
            Assert.Empty(Codes(refused));
            Assert.Contains("2 recovery codes left.", refused, StringComparison.Ordinal);
        }

        var code = Totp.Code(_secret, Totp.StepAt(DateTimeOffset.UtcNow));
        var page = await RenewAsync(client, code);
        var codes = Codes(page);
        Assert.Equal(10, codes.Length);
        Assert.Contains("download=\"homeport-recovery-codes.txt\"", page, StringComparison.Ordinal);
        Assert.Contains("data-hp-copy=\"recovery-codes\"", page, StringComparison.Ordinal);

        // Once: the page has only the count afterwards, and sending the form again says the code is used.
        Assert.Contains("10 recovery codes left.", await client.GetStringAsync(Page, Ct), StringComparison.Ordinal);
        var again = await RenewAsync(client, code);
        Assert.Contains("That code was used already.", again, StringComparison.Ordinal);
        Assert.Empty(Codes(again));

        var stored = await _test.WithDbAsync(db => db.Users.Where(u => u.Id == user.Id).Select(u => u.TotpRecoveryCodes).SingleAsync(Ct));
        Assert.Null(Totp.UseRecoveryCode(stored, "abcde-fghjk"));
        Assert.All(codes, c => Assert.NotNull(Totp.UseRecoveryCode(stored, c)));
        var entry = await _test.WithDbAsync(db => db.AuditLog.SingleAsync(a => a.Action == RecoveryCodes.RenewedAction, Ct));
        Assert.Equal((user.Id, $"User {user.Id} 'bob'"), (entry.UserId!.Value, entry.Detail));
        var mail = await smtp.WaitForAsync(m => m.To.Contains("bob@example.test", StringComparison.Ordinal));
        Assert.Equal("New recovery codes for your HomePort account", mail.Subject);
        Assert.DoesNotContain(codes, c => mail.Body.Contains(c, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nobody_makes_new_ones_while_the_apps_codes_cant_be_checked()
    {
        var user = await AddAsync("abcde-fghjk");
        await using (var scope = _test.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), "not base32!", Ct);
        }

        using var client = await _test.SignedInClientAsync(user);
        var page = await client.GetStringAsync(Page, Ct);

        Assert.Contains("1 recovery code left.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("recovery-new", page, StringComparison.Ordinal);
        Assert.Contains("Ask an Admin to reset two-factor sign-in", page, StringComparison.Ordinal);
    }

    private static async Task<string> RenewAsync(HttpClient client, string code)
    {
        using var response = await SigninFixture.PostFormAsync(client, "203.0.113.8", Page, await client.GetStringAsync(Page, Ct), "recovery-new", ("RenewCode", code));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private static string[] Codes(string page) =>
        List().Match(page) is { Success: true } list ? WebUtility.HtmlDecode(list.Groups[1].Value).Split('\n') : [];

    private async Task<User> AddAsync(params string[] codes)
    {
        var user = await _test.AddUserAsync("bob", GroupLevels.User, "bob@example.test", u =>
        {
            u.PasswordHash = UserRules.HashPassword(u, "Correct-horse-1");
            u.TotpRecoveryCodes = Totp.HashRecoveryCodes(codes);
        });
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(user.Id), _secret, Ct);
        return user;
    }

    private async Task SendMailToAsync(FakeSmtpServer smtp)
    {
        await using var scope = _test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(MailSettings.Section, new MailSettings
        {
            Host = "127.0.0.1",
            Port = smtp.Port,
            Security = MailSettings.SecurityNone,
            FromAddress = "homeport@example.test",
        }, Ct);
    }

    [GeneratedRegex("<pre[^>]*id=\"recovery-codes\"[^>]*>([^<]+)</pre>")]
    private static partial Regex List();
}
