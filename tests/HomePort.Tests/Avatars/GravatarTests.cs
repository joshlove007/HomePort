using HomePort.Data;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests.Avatars;

/// <summary>The Gravatar switch: off on a new install, as it was on one that's already in use, and nothing goes out while it's off.</summary>
public sealed class GravatarTests : IDisposable
{
    private const string Address = "https://www.gravatar.com/avatar/0123456789abcdef0123456789abcdef?s=100&d=mm";

    private readonly HomePortFactory _factory = new();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => _factory.Dispose();

    private Task<AvatarSettings> SettingsAsync() =>
        _factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<AvatarSettings>(AvatarSettings.Section, Cancel));

    private Task SwitchAsync(bool on) =>
        _factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(AvatarSettings.Section, new AvatarSettings { Gravatar = on }, Cancel));

    private Task StartAgainAsync() =>
        _factory.UpdateAsync(db => NewInstallDefaults.ApplyAsync(db, TimeProvider.System, Cancel));

    private Task ForgetAsync(string? json = null) => _factory.UpdateAsync(async db =>
    {
        await db.Settings.Where(s => s.Name == AvatarSettings.Section).ExecuteDeleteAsync(Cancel);
        if (json is not null)
        {
            db.Settings.Add(new SettingsSection { Name = AvatarSettings.Section, Json = json, Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        }
    });

    [Fact]
    public async Task A_new_install_starts_with_it_off_and_keeps_what_an_admin_chooses()
    {
        Assert.False((await SettingsAsync()).Gravatar);

        await SwitchAsync(true);
        await StartAgainAsync();

        Assert.True((await SettingsAsync()).Gravatar);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"sync":false}""")]
    public async Task An_install_with_accounts_that_never_had_the_switch_keeps_it_on(string? saved)
    {
        // What an updated install, or an older backup put back, looks like.
        await _factory.AddUserAsync("someone", GroupLevels.User);
        await ForgetAsync(saved);

        await StartAgainAsync();

        Assert.True((await SettingsAsync()).Gravatar);
    }

    [Fact]
    public async Task The_other_settings_stay_when_a_new_install_gets_it()
    {
        await ForgetAsync("""{"sync":false,"cronSchedule":"0 1 * * *"}""");

        await StartAgainAsync();

        var settings = await SettingsAsync();
        Assert.Equal((false, false, "0 1 * * *"), (settings.Gravatar, settings.Sync, settings.CronSchedule));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    public async Task Settings_that_cannot_be_read_are_left_alone_and_count_as_off(string damaged)
    {
        await ForgetAsync(damaged);

        await StartAgainAsync();

        Assert.Equal(damaged, await _factory.QueryAsync(db => db.Settings.Where(s => s.Name == AvatarSettings.Section).Select(s => s.Json).SingleAsync(Cancel)));
        Assert.False(await _factory.QueryAsync(db => Gravatar.IsOnAsync(new SettingsStore(db, TimeProvider.System), Cancel)));
    }

    [Fact]
    public async Task While_it_is_off_no_page_or_answer_names_gravatar_and_turning_it_on_brings_the_picture_back()
    {
        var admin = await _factory.AddUserAsync("pictured", GroupLevels.Admin);
        await _factory.UpdateAsync(db => db.Users.Where(u => u.Id == admin.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Image, Address), Cancel));
        await _factory.UpdateAsync(async db =>
        {
            await new SettingsStore(db, TimeProvider.System).SaveAsync("chat", new { enabled = true, groupId = GroupLevels.User }, Cancel);
            db.ChatMessages.Add(new ChatMessage { UserId = admin.Id, Username = "pictured", Text = "Hello", Time = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });
        using var client = await _factory.SignedInClientAsync(admin);
        string[] pages =
        [
            "/", "/account", "/account/picture", "/admin", "/admin/users", "/api/v2/users", $"/api/v2/users/{admin.Id}", "/api/v2/groups?includeUsers",
            "/api/v2/token/me", "/api/v2/launch", "/api/v2/plugins/chat/message",
        ];

        List<string> shown = [];
        foreach (var on in new[] { false, true })
        {
            await SwitchAsync(on);
            foreach (var page in pages)
            {
                using var response = await client.GetAsync(new Uri(page, UriKind.Relative), Cancel);
                if ((await response.Content.ReadAsStringAsync(Cancel)).Contains("gravatar.com/avatar", StringComparison.Ordinal))
                {
                    shown.Add($"{page} {on}");
                }
            }
        }

        Assert.DoesNotContain(shown, page => page.EndsWith("False", StringComparison.Ordinal));
        // Each of them does show it when it's on, so the list above isn't empty because a page wasn't there.
        Assert.Equal(pages.Select(page => $"{page} True"), shown);
        Assert.Equal(Address, await _factory.QueryAsync(db => db.Users.Where(u => u.Id == admin.Id).Select(u => u.Image).SingleAsync(Cancel)));
    }

    [Theory]
    [InlineData("https://www.gravatar.com/avatar/abc", true)]
    [InlineData("http://gravatar.com/avatar/abc", true)]
    [InlineData(" //secure.gravatar.com/avatar/abc", true)]
    [InlineData("https://www.gravatar.com./avatar/abc", true)]
    [InlineData("https://notgravatar.com/avatar/abc", false)]
    [InlineData("https://example.com/gravatar.com.png", false)]
    [InlineData("images/avatars/upload-1.png", false)]
    public void Only_gravatar_addresses_are_left_out(string image, bool gravatar)
    {
        Assert.Equal(gravatar ? null : image, Gravatar.Visible(image, gravatar: false));
        Assert.Equal(image, Gravatar.Visible(image, gravatar: true));
    }
}
