using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Users.Avatars;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Avatars;

/// <summary>HomePort with a fake directory and a stub for outgoing picture downloads, shared by one test class.</summary>
public sealed class AvatarFixture : IDisposable
{
    public static readonly byte[] Png = TestImages.Png;
    public static readonly byte[] Jpeg = TestImages.Jpeg;
    public static readonly byte[] OtherJpeg = TestImages.OtherJpeg;

    public AvatarFixture()
    {
        Factory = new HomePortFactory
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<LdapGateway>(Ldap);
                services.AddHttpClient<AvatarHttp>().ConfigurePrimaryHttpMessageHandler(() => Http);
                services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(Commands));
                // Tests run the refresh and the orphan sweep themselves; the hosted one would sweep files they set up.
                foreach (var hosted in services.Where(s => s.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) && s.ImplementationType == typeof(AvatarRefreshService)).ToList())
                {
                    services.Remove(hosted);
                }
            },
        };
    }

    public HomePortFactory Factory { get; }

    internal FakeLdapGateway Ldap { get; } = new();

    internal StubHttpHandler Http { get; } = new();

    /// <summary>The SQL the app runs, for tests that count queries.</summary>
    internal CommandRecorder Commands { get; } = new();

    /// <summary>A user; <paramref name="trusted"/> as if the directory, an import or an admin set the name and email.</summary>
    public async Task<User> AddUserAsync(string username, string? image = null, string? email = null, string? password = null, bool trusted = true)
    {
        User user = null!;
        await Factory.UpdateAsync(async db =>
        {
            user = new User { Username = username, Email = email, Image = image, Created = DateTime.UtcNow, IdentifiersTrusted = trusted };
            if (password is not null)
            {
                user.PasswordHash = LocalPasswords.Hash(user, password);
            }

            db.Users.Add(user);
            await db.SaveChangesAsync();
        });
        return user;
    }

    public async Task<string?> ImageOfAsync(int userId) =>
        await WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Id == userId).Select(u => u.Image).FirstAsync());

    public async Task SaveAsync<T>(string section, T value)
        where T : class =>
        await WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SettingsStore>().SaveAsync(section, value);
            return true;
        });

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>Runs the avatar hook as a sign-in with <paramref name="method"/> would.</summary>
    public Task SignedInAsync(User user, string method, Dictionary<string, string>? tokens = null) =>
        WithScopeAsync(async s =>
        {
            var http = new DefaultHttpContext { RequestServices = s };
            await s.GetRequiredService<AvatarSync>().OnSignedInAsync(new SignInEvent(http, user, method, null, tokens ?? []), TestContext.Current.CancellationToken);
            return true;
        });

    public string FileFor(string? reference) => Path.Combine(Factory.DataPath, "images", "avatars", AvatarFiles.FileOf(reference)!);

    public const string LookupAccount = "svc-photos@corp.test";

    /// <summary>A directory people sign in to as <c>&lt;name&gt;@corp.test</c>, with or without a lookup account for reading photos.</summary>
    public async Task UseDirectoryAsync(bool lookupAccount)
    {
        await SaveAsync(LdapSettings.Section, new LdapSettings
        {
            Enabled = true,
            Mode = LdapSettings.Both,
            Hosts = ["ldaps://dc.corp.test"],
            BaseDn = "DC=corp,DC=test",
            UserSuffix = "@corp.test",
            BindUsername = lookupAccount ? LookupAccount : string.Empty,
        });
        Ldap.Accounts[LookupAccount] = "Lookup-pass-1";
        await WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().ApplyAsync(LdapSettings.BindPasswordSecret, lookupAccount ? "Lookup-pass-1" : string.Empty);
            return true;
        });
    }

    public void Dispose()
    {
        Factory.Dispose();
        Http.Dispose();
    }
}

/// <summary>Remembers the text of every command a database context runs.</summary>
internal sealed class CommandRecorder : DbCommandInterceptor
{
    private readonly ConcurrentQueue<string> _texts = new();

    public IReadOnlyCollection<string> Texts => _texts;

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        _texts.Enqueue(command.CommandText);
        return ValueTask.FromResult(result);
    }
}

public sealed class AvatarSyncTests : IClassFixture<AvatarFixture>, IAsyncLifetime
{
    private readonly AvatarFixture _fixture;

    public AvatarSyncTests(AvatarFixture fixture) => _fixture = fixture;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings());
        await _fixture.UseDirectoryAsync(lookupAccount: true);
        await _fixture.SaveAsync(OidcProviderSettings.SectionFor("authentik"), new OidcProviderSettings { Enabled = true, DiscoveryUrl = "https://auth.corp.test/application/o/homeport/.well-known/openid-configuration" });
        _fixture.Http.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        _fixture.Http.Requests.Clear();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task A_directory_sign_in_reads_the_photo_as_the_person_without_a_lookup_account()
    {
        await _fixture.UseDirectoryAsync(lookupAccount: false);
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings());
        _fixture.Ldap.Accounts["photo.person@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.People["photo.person"] = new LdapPerson("photo.person@corp.test", "Photo Person", AvatarFixture.Jpeg);

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "photo.person"), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var image = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Username == "photo.person").Select(u => u.Image).FirstAsync(Cancel));
        Assert.Matches("^images/avatars/[0-9a-f]{32}\\.jpg\\?v=[0-9a-f]{8}$", image);
        Assert.Equal(AvatarFixture.Jpeg, await File.ReadAllBytesAsync(_fixture.FileFor(image), Cancel));
        Assert.Contains(_fixture.Ldap.Binds, b => b.Name == "photo.person@corp.test" && b.Lookup is { IncludePhoto: true });
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Name.Length == 0 && b.Lookup?.LoginName == "photo.person");
    }

    [Fact]
    public async Task A_directory_sign_in_whose_own_read_found_no_photo_does_not_ask_the_lookup_account()
    {
        await _fixture.SaveAsync(SigninSettings.Section, new SigninSettings());
        _fixture.Ldap.Accounts["no.photo@corp.test"] = "Dir-pass-1";
        _fixture.Ldap.People["no.photo"] = new LdapPerson("no.photo@corp.test", "No Photo", null);

        using var response = await SigninFixture.CompatLoginAsync(_fixture.Factory.AnonymousClient(), SigninFixture.NewIp(), ("username", "no.photo"), ("password", "Dir-pass-1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users.Where(u => u.Username == "no.photo").Select(u => u.Image).FirstAsync(Cancel)));
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Name == AvatarFixture.LookupAccount && b.Lookup?.LoginName == "no.photo");
    }

    [Fact]
    public async Task Without_the_sign_ins_own_read_the_lookup_account_reads_the_photo_and_an_anonymous_bind_finds_none()
    {
        var withAccount = await _fixture.AddUserAsync("lookup.person");
        var anonymous = await _fixture.AddUserAsync("anonymous.person");
        _fixture.Ldap.People["lookup.person"] = new LdapPerson(null, null, AvatarFixture.Png);
        _fixture.Ldap.People["anonymous.person"] = new LdapPerson(null, null, AvatarFixture.Png);

        // A two-factor sign-in finishes in a later request, so the hook has nothing from the sign-in's own read.
        await _fixture.SignedInAsync(withAccount, PasswordSignIn.LdapMethod);
        await _fixture.UseDirectoryAsync(lookupAccount: false);
        await _fixture.SignedInAsync(anonymous, PasswordSignIn.LdapMethod);

        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(withAccount.Id)));
        Assert.Contains(_fixture.Ldap.Binds, b => b.Name == AvatarFixture.LookupAccount && b.Lookup is { IncludePhoto: true, LoginName: "lookup.person" });
        Assert.Null(await _fixture.ImageOfAsync(anonymous.Id));
        Assert.Equal(0, await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel)));
        Assert.Null(await _fixture.ImageOfAsync(anonymous.Id));
    }

    [Fact]
    public async Task Entra_sign_ins_use_the_graph_photo()
    {
        var user = await _fixture.AddUserAsync("entra.person");
        _fixture.Http.Respond = _ => AvatarHttpTests.Image(AvatarFixture.Png);

        await _fixture.SignedInAsync(user, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });

        var request = Assert.Single(_fixture.Http.Requests);
        Assert.Equal(AvatarHttp.GraphPhotoUrl, request.Uri.OriginalString);
        Assert.Equal("Bearer synthetic-access-token", request.Authorization);
        var image = await _fixture.ImageOfAsync(user.Id);
        Assert.EndsWith(".png?v=" + AvatarFiles.Version(AvatarFixture.Png), image, StringComparison.Ordinal);
        Assert.DoesNotContain(_fixture.Factory.Logs.Entries, e => e.Message.Contains("synthetic-access-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_graph_photo_cut_off_mid_body_falls_back_to_the_directory()
    {
        var user = await _fixture.AddUserAsync("cut.off");
        _fixture.Ldap.People["cut.off"] = new LdapPerson(null, null, AvatarFixture.Jpeg);
        _fixture.Http.Respond = _ => AvatarHttpTests.Truncated(AvatarFixture.Png);

        await _fixture.SignedInAsync(user, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });

        Assert.Equal(AvatarFixture.Jpeg, await File.ReadAllBytesAsync(_fixture.FileFor(await _fixture.ImageOfAsync(user.Id)), Cancel));
    }

    [Fact]
    public async Task Other_providers_use_the_picture_claim()
    {
        var user = await _fixture.AddUserAsync("claim.person");
        _fixture.Http.Respond = request => request.RequestUri!.Host == "pictures.example.test" ? AvatarHttpTests.Image(AvatarFixture.Jpeg) : new HttpResponseMessage(HttpStatusCode.NotFound);

        await _fixture.SignedInAsync(user, "oidc:authentik", new() { ["picture"] = "https://pictures.example.test/claim.person.jpg" });

        Assert.Equal(AvatarFixture.Jpeg, await File.ReadAllBytesAsync(_fixture.FileFor(await _fixture.ImageOfAsync(user.Id)), Cancel));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_provider_picture_at_gravatar_is_only_fetched_while_gravatar_is_on(bool on)
    {
        var user = await _fixture.AddUserAsync(on ? "gravatar.claim.on" : "gravatar.claim.off");
        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings { Gravatar = on });
        _fixture.Http.Requests.Clear();
        _fixture.Http.Respond = _ => AvatarHttpTests.Image(AvatarFixture.Jpeg);

        await _fixture.SignedInAsync(user, "oidc:authentik", new() { ["picture"] = "https://secure.gravatar.com/avatar/abc" });

        Assert.Equal(on ? 1 : 0, _fixture.Http.Requests.Count);
        Assert.Equal(on, AvatarFiles.IsSynced(await _fixture.ImageOfAsync(user.Id)));
    }

    [Fact]
    public async Task Without_a_provider_picture_the_directory_photo_is_used_only_when_allowed()
    {
        var allowed = await _fixture.AddUserAsync("fallback.on", email: "fallback.on@corp.test");
        var refused = await _fixture.AddUserAsync("fallback.off");
        _fixture.Ldap.People["fallback.on@corp.test"] = new LdapPerson(null, null, AvatarFixture.Png);
        _fixture.Ldap.People["fallback.off"] = new LdapPerson(null, null, AvatarFixture.Png);

        await _fixture.SignedInAsync(allowed, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });
        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings { FromDirectory = false });
        await _fixture.SignedInAsync(refused, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });

        Assert.NotNull(await _fixture.ImageOfAsync(allowed.Id));
        Assert.Null(await _fixture.ImageOfAsync(refused.Id));
    }

    [Fact]
    public async Task Nothing_is_synced_while_sync_is_off_or_for_local_sign_ins()
    {
        var user = await _fixture.AddUserAsync("sync.off");
        _fixture.Ldap.People["sync.off"] = new LdapPerson(null, null, AvatarFixture.Png);
        _fixture.Http.Respond = _ => AvatarHttpTests.Image(AvatarFixture.Png);

        await _fixture.SignedInAsync(user, PasswordSignIn.LocalMethod);
        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings { Sync = false });
        await _fixture.SignedInAsync(user, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });
        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);

        Assert.Null(await _fixture.ImageOfAsync(user.Id));
        Assert.Empty(_fixture.Http.Requests);
    }

    [Fact]
    public async Task Hand_picked_pictures_stay_unless_overwriting_is_on()
    {
        const string own = "https://example.test/my-own.png";
        var user = await _fixture.AddUserAsync("hand.picked", image: own);
        _fixture.Ldap.People["hand.picked"] = new LdapPerson(null, null, AvatarFixture.Png);

        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        Assert.Equal(own, await _fixture.ImageOfAsync(user.Id));

        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings { Overwrite = true });
        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(user.Id)));
    }

    [Fact]
    public async Task Gravatar_group_and_provider_pictures_are_replaced()
    {
        await _fixture.Factory.UpdateAsync(async db =>
        {
            (await db.Groups.FirstAsync(g => g.Id == GroupLevels.User, Cancel)).Image = "https://cdn.example.test/default-user.png";
            await db.SaveChangesAsync(Cancel);
        });
        var gravatar = await _fixture.AddUserAsync("gravatar.person", image: "https://www.gravatar.com/avatar/abc?s=100&d=mm");
        var group = await _fixture.AddUserAsync("group.person", image: "https://cdn.example.test/default-user.png");
        var claim = await _fixture.AddUserAsync("claim.url", image: "https://pictures.example.test/claim.url.png");
        foreach (var name in new[] { "gravatar.person", "group.person" })
        {
            _fixture.Ldap.People[name] = new LdapPerson(null, null, AvatarFixture.Png);
        }

        _fixture.Http.Respond = _ => AvatarHttpTests.Image(AvatarFixture.Png);

        await _fixture.SignedInAsync(gravatar, PasswordSignIn.LdapMethod);
        await _fixture.SignedInAsync(group, PasswordSignIn.LdapMethod);
        await _fixture.SignedInAsync(claim, "oidc:authentik", new() { ["picture"] = "https://pictures.example.test/claim.url.png" });

        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(gravatar.Id)));
        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(group.Id)));
        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(claim.Id)));
    }

    [Fact]
    public async Task A_new_synced_picture_replaces_the_old_file_and_the_same_one_changes_nothing()
    {
        var user = await _fixture.AddUserAsync("resync.person");
        _fixture.Ldap.People["resync.person"] = new LdapPerson(null, null, AvatarFixture.Jpeg);
        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        var first = await _fixture.ImageOfAsync(user.Id);

        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        Assert.Equal(first, await _fixture.ImageOfAsync(user.Id));

        _fixture.Ldap.People["resync.person"] = new LdapPerson(null, null, AvatarFixture.OtherJpeg);
        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        var second = await _fixture.ImageOfAsync(user.Id);

        Assert.NotEqual(first, second);
        Assert.False(File.Exists(_fixture.FileFor(first)));
        Assert.Equal(AvatarFixture.OtherJpeg, await File.ReadAllBytesAsync(_fixture.FileFor(second), Cancel));
    }

    [Fact]
    public async Task A_replaced_file_that_a_tab_or_group_still_uses_is_kept()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_fixture.Factory.DataPath, "images", "avatars")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "shared-tab.png"), AvatarFixture.Png, Cancel);
        await File.WriteAllBytesAsync(Path.Combine(folder, "shared-group.png"), AvatarFixture.Png, Cancel);
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.Tabs.Add(new Tab { Name = "Shares an avatar file", Url = "https://x.test", Image = "images/avatars/shared-tab.png", Enabled = true });
            db.Groups.Add(new Group { Id = 77, Name = "Shares an avatar file", Image = "/images/avatars/shared-group.png?v=1" });
            await db.SaveChangesAsync(Cancel);
        });
        var tabShare = await _fixture.AddUserAsync("shares.tab", image: "images/avatars/shared-tab.png");
        var groupShare = await _fixture.AddUserAsync("shares.group", image: "images/avatars/shared-group.png");
        _fixture.Ldap.People["shares.tab"] = new LdapPerson(null, null, AvatarFixture.Jpeg);
        _fixture.Ldap.People["shares.group"] = new LdapPerson(null, null, AvatarFixture.Jpeg);

        await _fixture.SignedInAsync(tabShare, PasswordSignIn.LdapMethod);
        await _fixture.SignedInAsync(groupShare, PasswordSignIn.LdapMethod);

        Assert.NotEqual("images/avatars/shared-tab.png", await _fixture.ImageOfAsync(tabShare.Id));
        Assert.NotEqual("images/avatars/shared-group.png", await _fixture.ImageOfAsync(groupShare.Id));
        Assert.True(File.Exists(Path.Combine(folder, "shared-tab.png")));
        Assert.True(File.Exists(Path.Combine(folder, "shared-group.png")));
    }

    [Fact]
    public async Task A_directory_photo_that_is_not_an_image_is_ignored()
    {
        var user = await _fixture.AddUserAsync("bad.photo");
        var cut = await _fixture.AddUserAsync("cut.photo");
        _fixture.Ldap.People["bad.photo"] = new LdapPerson(null, null, "not a picture"u8.ToArray());
        _fixture.Ldap.People["cut.photo"] = new LdapPerson(null, null, AvatarFixture.Png[..^12]);

        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        await _fixture.SignedInAsync(cut, PasswordSignIn.LdapMethod);

        Assert.Null(await _fixture.ImageOfAsync(user.Id));
        Assert.Null(await _fixture.ImageOfAsync(cut.Id));
    }

    [Fact]
    public async Task The_scheduled_refresh_reads_every_enabled_users_directory_photo()
    {
        var withPhoto = await _fixture.AddUserAsync("refresh.one");
        var withoutPhoto = await _fixture.AddUserAsync("refresh.none");
        var disabled = await _fixture.AddUserAsync("refresh.disabled");
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == disabled.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, true), Cancel));
        _fixture.Ldap.People["refresh.one"] = new LdapPerson(null, null, AvatarFixture.Png);
        _fixture.Ldap.People["refresh.disabled"] = new LdapPerson(null, null, AvatarFixture.Png);

        var updated = await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel));

        Assert.True(updated >= 1);
        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(withPhoto.Id)));
        Assert.Null(await _fixture.ImageOfAsync(withoutPhoto.Id));
        Assert.Null(await _fixture.ImageOfAsync(disabled.Id));
        Assert.Contains(_fixture.Ldap.Binds, b => b.Lookup is { IncludePhoto: true, LoginName: "refresh.one" });
    }

    [Fact]
    public async Task Self_chosen_names_never_fetch_someone_elses_photo_but_a_directory_link_does()
    {
        // "renamed" changed their own name to a colleague's; "linked" has a different name but a link the directory made.
        var renamed = await _fixture.AddUserAsync("ceo.person", email: "ceo.person@corp.test", trusted: false);
        var linked = await _fixture.AddUserAsync("nickname", trusted: false);
        _fixture.Ldap.People["ceo.person"] = new LdapPerson(null, null, AvatarFixture.Png);
        _fixture.Ldap.People["ceo.person@corp.test"] = new LdapPerson(null, null, AvatarFixture.Png);
        _fixture.Ldap.People["linked.login"] = new LdapPerson(null, null, AvatarFixture.Jpeg);
        var ldap = await _fixture.WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section));
        await _fixture.Factory.UpdateAsync(async db =>
        {
            db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = PasswordSignIn.DirectoryIssuer(ldap), Subject = "linked.login", UserId = linked.Id, Linked = DateTime.UtcNow });
            await db.SaveChangesAsync(Cancel);
        });

        await _fixture.SignedInAsync(renamed, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });
        await _fixture.SignedInAsync(renamed, PasswordSignIn.LdapMethod);
        await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel));

        Assert.Null(await _fixture.ImageOfAsync(renamed.Id));
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Lookup?.LoginName is "ceo.person" or "ceo.person@corp.test");
        Assert.Equal(AvatarFixture.Jpeg, await File.ReadAllBytesAsync(_fixture.FileFor(await _fixture.ImageOfAsync(linked.Id)), Cancel));
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Lookup?.LoginName == "nickname");
    }

    [Fact]
    public async Task A_long_linked_name_is_looked_up_in_full_and_look_alike_names_keep_their_own_photos()
    {
        // The link holds the first 200 characters of the name, which here is another entry's whole name.
        var longName = new string('l', 200) + ".long.name";
        var cut = longName[..200];
        var longUser = await _fixture.AddUserAsync(longName);
        // The same short name as a directory login and inside a principal name of another domain.
        var shortUser = await _fixture.AddUserAsync("jo.ann");
        var otherDomain = await _fixture.AddUserAsync("jo.ann@other.test");
        _fixture.Ldap.People[cut] = new LdapPerson(null, null, AvatarFixture.OtherJpeg);
        _fixture.Ldap.People[longName] = new LdapPerson(null, null, AvatarFixture.Jpeg);
        _fixture.Ldap.People["jo.ann"] = new LdapPerson(null, null, AvatarFixture.Png);
        var ldap = await _fixture.WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section));
        await _fixture.Factory.UpdateAsync(async db =>
        {
            foreach (var (user, subject) in new[] { (longUser, cut), (shortUser, "jo.ann"), (otherDomain, "jo.ann@other.test") })
            {
                db.ExternalLogins.Add(new ExternalLogin { Provider = DirectoryIdentity.Provider, Issuer = PasswordSignIn.DirectoryIssuer(ldap), Subject = subject, UserId = user.Id, Linked = DateTime.UtcNow });
            }

            await db.SaveChangesAsync(Cancel);
        });

        // A sign-in without its own read falls back to the lookup account, then the scheduled refresh.
        await _fixture.SignedInAsync(longUser, PasswordSignIn.LdapMethod);
        await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel));

        Assert.Equal([longName], AvatarSync.LookupNames(cut, false, longName, null));
        Assert.Equal(AvatarFixture.Jpeg, await File.ReadAllBytesAsync(_fixture.FileFor(await _fixture.ImageOfAsync(longUser.Id)), Cancel));
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Lookup?.LoginName == cut);
        Assert.Equal(AvatarFixture.Png, await File.ReadAllBytesAsync(_fixture.FileFor(await _fixture.ImageOfAsync(shortUser.Id)), Cancel));
        Assert.Null(await _fixture.ImageOfAsync(otherDomain.Id));
        Assert.Contains(_fixture.Ldap.Binds, b => b.Lookup?.LoginName == "jo.ann@other.test");
    }

    [Theory]
    [InlineData("linked", true, "name", "name@corp.test", new[] { "linked" })]
    [InlineData("linked", false, "name", null, new[] { "linked" })]
    [InlineData(null, true, "name", "name@corp.test", new[] { "name", "name@corp.test" })]
    [InlineData(null, true, "name", "name@placeholder.eml", new[] { "name" })]
    [InlineData(null, false, "name", "name@corp.test", new string[0])]
    public void Only_linked_or_trusted_names_are_looked_up(string? linked, bool trusted, string username, string? email, string[] expected) =>
        Assert.Equal(expected, AvatarSync.LookupNames(linked, trusted, username, email));

    [Fact]
    public async Task A_refused_lookup_account_stops_the_refresh_after_one_bind()
    {
        await _fixture.AddUserAsync("stale.one", email: "stale.one@corp.test");
        await _fixture.AddUserAsync("stale.two", email: "stale.two@corp.test");
        await _fixture.WithScopeAsync(async s =>
        {
            await s.GetRequiredService<SecretStore>().SetAsync(LdapSettings.BindPasswordSecret, "Stale-pass-0");
            return true;
        });
        int LookupBinds() => _fixture.Ldap.Binds.Count(b => b.Name == AvatarFixture.LookupAccount);
        var before = LookupBinds();

        Assert.Equal(0, await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel)));
        Assert.Equal(before + 1, LookupBinds());

        Assert.Equal(0, await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel)));
        Assert.Equal(before + 2, LookupBinds());
        Assert.DoesNotContain(_fixture.Factory.Logs.Entries, e => e.Message.Contains("Stale-pass-0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_refresh_stops_at_any_lookup_the_directory_does_not_answer_with_success()
    {
        await _fixture.AddUserAsync("failed.one");
        await _fixture.AddUserAsync("failed.two");
        var before = _fixture.Ldap.Binds.Count;
        _fixture.Ldap.Outage = LdapBindStatus.Failed;
        try
        {
            Assert.Equal(0, await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel)));
        }
        finally
        {
            _fixture.Ldap.Outage = null;
        }

        Assert.Equal(before + 1, _fixture.Ldap.Binds.Count);
    }

    [Fact]
    public async Task The_refresh_uses_one_directory_and_stops_when_the_settings_name_another()
    {
        var first = await _fixture.AddUserAsync("moved.one");
        var second = await _fixture.AddUserAsync("moved.two");
        _fixture.Ldap.People["moved.one"] = new LdapPerson(null, null, AvatarFixture.Png);
        _fixture.Ldap.People["moved.two"] = new LdapPerson(null, null, AvatarFixture.Png);
        // The refresh goes through every enabled user in the fixture's shared database, so which user it binds for first
        // depends on the tests that ran before (one with a user name and an email takes two binds). Only this test's
        // users take part, so exactly one bind is expected.
        var others = await _fixture.WithScopeAsync(s => s.GetRequiredService<HomePortDb>().Users
            .Where(u => !u.Disabled && u.Id != first.Id && u.Id != second.Id).Select(u => u.Id).ToListAsync(Cancel));
        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => others.Contains(u.Id)).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, true), Cancel));
        var before = _fixture.Ldap.Binds.Count;
        var moved = false;
        _fixture.Ldap.DuringBind = async () =>
        {
            if (!moved)
            {
                moved = true;
                var ldap = await _fixture.WithScopeAsync(s => s.GetRequiredService<SettingsStore>().GetAsync<LdapSettings>(LdapSettings.Section));
                ldap.Hosts = ["ldaps://other-dc.elsewhere.test"];
                await _fixture.SaveAsync(LdapSettings.Section, ldap);
            }
        };
        try
        {
            Assert.Equal(0, await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel)));
        }
        finally
        {
            _fixture.Ldap.DuringBind = null;
            await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => others.Contains(u.Id)).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, false), Cancel));
        }

        var binds = _fixture.Ldap.Binds.Skip(before).Select(b => b.Lookup?.LoginName).ToList();
        Assert.Equal(["moved.one"], binds);
        Assert.Equal(["ldaps://dc.corp.test"], _fixture.Ldap.BoundHosts.Skip(before));
        Assert.Null(await _fixture.ImageOfAsync(first.Id));
        Assert.Null(await _fixture.ImageOfAsync(second.Id));
        Assert.Contains(_fixture.Factory.Logs.Entries, e => e.Message.Contains("directory settings changed while it ran", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Group_images_are_read_once_per_refresh_and_only_when_the_rules_need_them()
    {
        for (var i = 0; i < 3; i++)
        {
            await _fixture.AddUserAsync($"picked.{i}", image: $"https://example.test/picked-{i}.png");
        }

        var fresh = await _fixture.AddUserAsync("no.picture.yet");
        _fixture.Ldap.People["no.picture.yet"] = new LdapPerson(null, null, AvatarFixture.Png);
        int GroupReads() => _fixture.Commands.Texts.Count(t => t.TrimStart().StartsWith("SELECT \"g\".\"Image\"", StringComparison.Ordinal) && t.Contains("FROM \"Groups\"", StringComparison.Ordinal));

        var before = GroupReads();
        await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel));
        Assert.Equal(before + 1, GroupReads());

        await _fixture.Factory.UpdateAsync(db => db.Users.Where(u => u.Id == fresh.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Image, (string?)null), Cancel));
        before = GroupReads();
        await _fixture.SignedInAsync(fresh, PasswordSignIn.LdapMethod);
        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(fresh.Id)));
        Assert.Equal(before, GroupReads());
    }

    [Fact]
    public async Task An_uploaded_picture_is_not_fetched_for_unless_overwriting_is_on()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_fixture.Factory.DataPath, "images", "avatars")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "upload-kept.png"), AvatarFixture.Png, Cancel);
        var user = await _fixture.AddUserAsync("upload.kept", image: "images/avatars/upload-kept.png?v=0a0b0c0d");
        _fixture.Ldap.People["upload.kept"] = new LdapPerson(null, null, AvatarFixture.Jpeg);
        _fixture.Http.Respond = _ => AvatarHttpTests.Image(AvatarFixture.Jpeg);

        await _fixture.SignedInAsync(user, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });
        await _fixture.SignedInAsync(user, PasswordSignIn.LdapMethod);
        await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshDirectoryPhotosAsync(Cancel));

        Assert.Empty(_fixture.Http.Requests);
        Assert.DoesNotContain(_fixture.Ldap.Binds, b => b.Lookup?.LoginName == "upload.kept");
        Assert.Equal("images/avatars/upload-kept.png?v=0a0b0c0d", await _fixture.ImageOfAsync(user.Id));

        await _fixture.SaveAsync(AvatarSettings.Section, new AvatarSettings { Overwrite = true });
        await _fixture.SignedInAsync(user, "oidc:entra", new() { ["graph"] = "synthetic-access-token" });

        Assert.Single(_fixture.Http.Requests);
        Assert.True(AvatarFiles.IsSynced(await _fixture.ImageOfAsync(user.Id)));
    }

    [Fact]
    public async Task The_scheduled_refresh_does_nothing_without_a_directory()
    {
        await _fixture.SaveAsync(LdapSettings.Section, new LdapSettings());
        var user = await _fixture.AddUserAsync("refresh.nodirectory");
        _fixture.Ldap.People["refresh.nodirectory"] = new LdapPerson(null, null, AvatarFixture.Png);

        var refresh = await _fixture.WithScopeAsync(s => s.GetRequiredService<AvatarSync>().RefreshPhotosAsync(Cancel));

        // Said, rather than "checked, 0 updated".
        Assert.Equal((0, false), (refresh.Updated, refresh.Stopped));
        Assert.Contains("no directory", refresh.NotRun, StringComparison.Ordinal);
        Assert.Null(await _fixture.ImageOfAsync(user.Id));
    }
}
