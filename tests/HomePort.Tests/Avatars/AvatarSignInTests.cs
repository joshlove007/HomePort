using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Users.Avatars;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Avatars;

/// <summary>Profile pictures through the real sign-in flows: the compat cookie and two-factor sign-ins.</summary>
public sealed partial class AvatarSignInTests : IClassFixture<AvatarFixture>, IAsyncLifetime
{
    private readonly AvatarFixture _fixture;

    public AvatarSignInTests(AvatarFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings());
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings());
        // No lookup account: only the sign-in's own read can find a photo.
        await _fixture.UseDirectoryAsync(lookupAccount: false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task The_compat_cookie_is_issued_again_with_the_synced_picture()
    {
        _fixture.Ldap.Accounts["cookie.person@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.People["cookie.person"] = new LdapPerson("cookie.person@corp.test", "Cookie Person", AvatarFixture.Png);

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "cookie.person"), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var image = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Username == "cookie.person").Select(u => u.Image).FirstAsync(Cancel));
        Assert.True(AvatarFiles.IsSynced(image));
        // The browser keeps the last cookie of a name in a response.
        var token = SigninFixture.SetCookies(response)
            .Select(header => header.Split(';')[0].Split('=', 2))
            .Last(pair => pair[0].StartsWith(CompatKeys.CookiePrefix, StringComparison.Ordinal) && pair[1].Length > 0)[1];
        using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[1]));
        Assert.Equal(image, payload.RootElement.GetProperty("image").GetString());
    }

    [Fact]
    public async Task A_two_factor_directory_sign_in_keeps_the_photo_it_read_until_the_code_is_entered()
    {
        _fixture.Ldap.Accounts["tfa.person@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.People["tfa.person"] = new LdapPerson("tfa.person@corp.test", "Tfa Person", null);
        using (var first = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "tfa.person"), ("password", "Dir-pass-1")))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        var userId = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Username == "tfa.person").Select(u => u.Id).FirstAsync(Cancel));
        await _fixture.WithScopeAsync(async s =>
        {
            var db = s.GetRequiredService<HomePortDb>();
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.TotpRecoveryCodes, Totp.HashRecoveryCodes(["abcde-fghjk"])), Cancel);
            await s.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(userId), Totp.NewSecret());
            return true;
        });
        _fixture.Ldap.People["tfa.person"] = new LdapPerson("tfa.person@corp.test", "Tfa Person", AvatarFixture.Jpeg);
        using var client = _fixture.Factory.AnonymousClient();
        var ip = SigninFixture.NewIp();

        using var step1 = await SigninFixture.PostSignInPageAsync(client, ip, string.Empty, "signin", ("Username", "tfa.person"), ("Password", "Dir-pass-1"));
        var html = await step1.Content.ReadAsStringAsync(Cancel);
        Assert.Null(await _fixture.ImageOfAsync(userId));
        using var step2 = await SigninFixture.PostFormAsync(client, ip, new Uri("/signin", UriKind.Relative), html, "signin-2fa", ("PendingKey", PendingKey().Match(html).Groups[1].Value), ("Code", "ABCDE-FGHJK"));

        Assert.Equal(HttpStatusCode.Redirect, step2.StatusCode);
        var image = await _fixture.ImageOfAsync(userId);
        Assert.True(AvatarFiles.IsSynced(image));
        Assert.Equal(AvatarFixture.Jpeg, await File.ReadAllBytesAsync(_fixture.FileFor(image), Cancel));
        Assert.Equal(0, _fixture.Factory.Services.GetRequiredService<TwoFactorPending>().PhotoBytesHeld);
    }

    [Fact]
    public void Photos_kept_with_two_factor_challenges_are_bounded_and_released()
    {
        var clock = new Clock();
        var pending = new TwoFactorPending(clock, new EphemeralDataProtectionProvider());
        TwoFactorPending.Entry For(int userId) => new(userId, PasswordSignIn.LdapMethod, false, false, "/", "stamp");
        var small = Photo(new byte[1000]);

        var kept = pending.Add(For(1), "pw-1", small)!;
        var tooBig = pending.Add(For(2), "pw-2", Photo(new byte[TwoFactorPending.MaxPhotoBytes + 1]))!;
        var expiring = pending.Add(For(3), "pw-3", small)!;
        Assert.Equal(2000, pending.PhotoBytesHeld);

        Assert.Equal("pw-1", pending.Take(kept, out var photo));
        Assert.Same(small, photo);
        Assert.Equal("pw-2", pending.Take(tooBig, out var dropped));
        Assert.Null(dropped);
        clock.Now += TimeSpan.FromMinutes(6);
        Assert.Null(pending.Take(expiring, out var expired));
        Assert.Null(expired);
        Assert.Equal(0, pending.PhotoBytesHeld);
    }

    private static DirectoryPhoto Photo(byte[] bytes)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        DirectoryPhoto.Remember(http, new LdapPerson(null, null, bytes, PhotoRead: true));
        return DirectoryPhoto.Take(http)!;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [GeneratedRegex("name=\"PendingKey\" value=\"([^\"]+)\"")]
    private static partial Regex PendingKey();
}
