using HomePort.Data;
using HomePort.Integrations.Ship;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Homepage.Widgets.Ship;
using HomePort.Web.Mail;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Which files a <c>file:</c> setting may name (<see cref="SecretFileRule"/>).</summary>
public sealed class SecretFileRuleTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly string _folder;
    private readonly string _data;

    public SecretFileRuleTests()
    {
        _folder = Directory.CreateDirectory(Path.Combine(_temp.Path, "secrets")).FullName;
        _data = Directory.CreateDirectory(Path.Combine(_temp.Path, "config")).FullName;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private SecretFileRule Rule => new(_folder, _data);

    public void Dispose() => _temp.Dispose();

    private static string Write(params string[] path)
    {
        var file = Path.Combine(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "synthetic");
        return file;
    }

    private static void Link(string link, string target, bool folder = false)
    {
        try
        {
            _ = folder ? Directory.CreateSymbolicLink(link, target) : File.CreateSymbolicLink(link, target);
        }
        catch (Exception exception) when (OperatingSystem.IsWindows() && exception is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("This machine doesn't let the tests make symbolic links.");
        }
    }

    [Fact]
    public void The_folder_is_run_secrets_unless_the_server_says_otherwise()
    {
        Assert.Equal("/run/secrets", new SecretFileRule(null, _data).Folder);
        Assert.Equal("/run/secrets", new SecretFileRule(" ", _data).Folder);
        var rule = new SecretFileRule(null, _data);
        Assert.Null(rule.Problem("file:/run/secrets/smtp_password"));
        Assert.Contains("/run/secrets", rule.Problem("file:/etc/passwd"), StringComparison.Ordinal);
        Assert.Contains("HomePort__SecretFileFolder", rule.Problem("file:/run/secrets-other/name"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("relative/name")]
    [InlineData("name")]
    [InlineData("")]
    [InlineData("//server.example.test/share/name")]
    [InlineData(@"\\server.example.test\share\name")]
    [InlineData(@"/\server.example.test\share\name")]
    [InlineData(@"\\?\C:\run\secrets\name")]
    [InlineData(@"\\.\C:\run\secrets\name")]
    [InlineData(@"\??\C:\run\secrets\name")]
    [InlineData(@"\\?\UNC\server.example.test\share\name")]
    [InlineData("C:name")]
    [InlineData("/run/secrets/../../etc/passwd")]
    [InlineData(@"/run/secrets\..\..\etc\passwd")]
    [InlineData("/run/secrets/a/../name")]
    [InlineData("/run/secrets/na\0me")]
    [InlineData("/run/secrets/na\nme")]
    [InlineData("/run/secrets")]
    [InlineData("/run/secrets/")]
    [InlineData("/run/secretsx/name")]
    [InlineData("/etc/passwd")]
    [InlineData("/proc/self/environ")]
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData("D:/elsewhere/name")]
    public void Every_other_form_is_refused(string path)
    {
        var rule = new SecretFileRule(null, _data);

        Assert.NotNull(rule.Problem("file:" + path));
        Assert.Null(rule.Find("file:" + path).Path);
        Assert.Null(rule.LastWritten("file:" + path));
    }

    [Theory]
    [InlineData("/run/secrets/name")]
    [InlineData("FILE:/run/secrets/name")]
    [InlineData("http://example.test")]
    public void Without_the_prefix_its_refused(string reference) => Assert.NotNull(Rule.Problem(reference));

    [Fact]
    public void Windows_streams_and_wildcards_are_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Ordinary characters in a Linux file name.");
        var file = Write(_folder, "name");

        Assert.NotNull(Rule.Problem($"file:{file}:stream"));
        Assert.NotNull(Rule.Problem($"file:{_folder}\\n?me"));
        Assert.Equal(file, Rule.Find("file:" + file.ToUpperInvariant()).Path, ignoreCase: true);
    }

    [Fact]
    public void A_file_in_the_folder_is_allowed_and_a_missing_one_isnt_a_problem()
    {
        var file = Write(_folder, "name");
        var deeper = Write(_folder, "app", "..name");

        Assert.Equal((file, null), Rule.Find("file:" + file));
        Assert.Equal((deeper, null), Rule.Find("file:" + deeper));
        Assert.Null(Rule.Problem($" file:{file} "));
        Assert.Null(Rule.Problem(null));
        Assert.Null(Rule.Problem(" "));
        Assert.Equal((null, null), Rule.Find("file:" + Path.Combine(_folder, "missing")));
        // A folder is no file.
        Assert.Equal((null, null), Rule.Find("file:" + Path.Combine(_folder, "app")));
        Assert.Equal(File.GetLastWriteTimeUtc(file), Rule.LastWritten("file:" + file));
        Assert.Null(Rule.LastWritten("file:" + Path.Combine(_folder, "missing")));
    }

    [Fact]
    public void A_refused_path_gets_the_same_answer_there_or_not()
    {
        var there = Write(_temp.Path, "elsewhere", "name");

        Assert.Equal(Rule.Problem("file:" + there), Rule.Problem("file:" + there + "-missing"));
    }

    [Theory]
    [InlineData("disk", "whole disk")]
    [InlineData("contains", "contains HomePort's own data folder")]
    [InlineData("same", "data folder")]
    [InlineData("inside", "is in HomePort's own data folder")]
    [InlineData("relative", "absolute path")]
    public void A_folder_that_reaches_too_far_is_ignored(string which, string why)
    {
        var key = Write(_data, "keys", "key.xml");
        var folder = which switch
        {
            "disk" => Path.GetPathRoot(_temp.Path)!,
            "contains" => _temp.Path,
            "same" => _data,
            "inside" => Path.Combine(_data, "keys"),
            _ => "secrets",
        };

        AssertIgnored(new SecretFileRule(folder, _data), folder, why, key);
    }

    [Fact]
    public void The_real_folders_are_compared_when_theyre_links()
    {
        var key = Write(_data, "keys", "key.xml");
        var (wide, disk, config) = (Path.Combine(_temp.Path, "wide"), Path.Combine(_temp.Path, "disk"), Path.Combine(_temp.Path, "config-link"));
        Link(wide, _temp.Path, folder: true);
        Link(disk, Path.GetPathRoot(_temp.Path)!, folder: true);
        Link(config, _data, folder: true);

        AssertIgnored(new SecretFileRule(wide, _data), wide, "contains", key);
        AssertIgnored(new SecretFileRule(disk, _data), disk, "whole disk", key);
        // The data folder is a link itself.
        AssertIgnored(new SecretFileRule(_data, config), _data, "data folder", key);
        AssertIgnored(new SecretFileRule(Path.Combine(_data, "keys"), config), Path.Combine(_data, "keys"), "is in", key);
        AssertIgnored(new SecretFileRule(config, _data), config, "data folder", key);
        Assert.Null(new SecretFileRule(_folder, config).FolderProblem);
    }

    private static void AssertIgnored(SecretFileRule rule, string folder, string why, string key)
    {
        Assert.Contains(why, rule.FolderProblem, StringComparison.Ordinal);
        Assert.Contains(folder, rule.FolderProblem, StringComparison.Ordinal);
        Assert.Equal(SecretFileRule.DefaultFolder, rule.Folder);
        Assert.Null(rule.Problem("file:/run/secrets/name"));
        Assert.NotNull(rule.Problem("file:" + key));
        Assert.Null(rule.Find("file:" + key).Path);
    }

    [Fact]
    public void The_data_folder_is_refused_even_when_it_moves_into_the_allowed_one_later()
    {
        var config = Path.Combine(_temp.Path, "config-link");
        var rule = new SecretFileRule(_folder, config);
        var key = Write(_folder, "inner", "key.xml");
        var other = Write(_folder, "inner-other", "name");
        Assert.Equal((key, null), rule.Find("file:" + key));

        Link(config, Path.Combine(_folder, "inner"), folder: true);

        Assert.Contains("data folder", rule.Problem("file:" + key), StringComparison.Ordinal);
        Assert.Equal(rule.Problem("file:" + key), rule.Problem("file:" + key + "-missing"));
        Assert.Null(rule.Find("file:" + key).Path);
        Assert.Equal((other, null), rule.Find("file:" + other));
    }

    [Fact]
    public async Task HomePort_starts_with_a_wrong_folder_and_says_so()
    {
        using var data = new TempDirectory();
        using var factory = new HomePortFactory { DataFolder = data.Path, Settings = [("HomePort:SecretFileFolder", data.Path)] };
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/signin", UriKind.Relative), Ct);

        response.EnsureSuccessStatusCode();
        Assert.Contains(factory.Logs.Entries, entry => entry.Message.Contains("HomePort__SecretFileFolder", StringComparison.Ordinal));
        Assert.Equal("/run/secrets", factory.Services.GetRequiredService<SecretFileRule>().Folder);
    }

    [Fact]
    public void A_link_that_stays_in_the_folder_is_followed()
    {
        // As Kubernetes mounts a secret: name -> ..data/name, ..data -> ..2026_12_31.
        var file = Write(_folder, "..2026_12_31", "name");
        Link(Path.Combine(_folder, "..data"), "..2026_12_31", folder: true);
        Link(Path.Combine(_folder, "name"), Path.Combine("..data", "name"));
        Link(Path.Combine(_folder, "absolute"), file);
        Directory.CreateDirectory(Path.Combine(_folder, "app"));
        Link(Path.Combine(_folder, "app", "up"), Path.Combine("..", "name"));

        foreach (var name in new[] { "name", "absolute", Path.Combine("app", "up") })
        {
            Assert.Equal((file, null), Rule.Find("file:" + Path.Combine(_folder, name)));
        }
    }

    [Fact]
    public void A_link_that_leads_out_is_refused_wherever_it_is()
    {
        var outside = Write(_temp.Path, "elsewhere", "name");
        Link(Path.Combine(_folder, "absolute"), outside);
        Link(Path.Combine(_folder, "relative"), Path.Combine("..", "elsewhere", "name"));
        Link(Path.Combine(_folder, "dir"), Path.Combine(_temp.Path, "elsewhere"), folder: true);
        Link(Path.Combine(_folder, "chain"), "absolute");
        Link(Path.Combine(_folder, "gone"), outside + "-missing");
        // Out and back in again is out.
        Link(Path.Combine(_folder, "back"), Path.Combine("..", "secrets", "name"));
        Link(Path.Combine(_folder, "loop"), "loop");
        Write(_folder, "name");

        foreach (var name in new[] { "absolute", "relative", Path.Combine("dir", "name"), "chain", "gone", "back", "loop" })
        {
            var (path, problem) = Rule.Find("file:" + Path.Combine(_folder, name));
            Assert.Null(path);
            Assert.Contains("link", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_folders_themselves_may_be_reached_through_links()
    {
        var file = Write(_folder, "name");
        var run = Path.Combine(_temp.Path, "run");
        Link(run, _folder, folder: true);
        Link(Path.Combine(_folder, "through-run"), Path.Combine(run, "name"));

        Assert.EndsWith("name", new SecretFileRule(run, _data).Find("file:" + Path.Combine(run, "name")).Path, StringComparison.Ordinal);
        Assert.EndsWith("name", new SecretFileRule(run, _data).Find("file:" + Path.Combine(run, "through-run")).Path, StringComparison.Ordinal);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Only_a_regular_file_of_a_sensible_size_is_read()
    {
        var file = Write(_folder, "name");
        Assert.Equal("synthetic", await SecretFileRule.ReadAsync(file, Ct));
        await File.WriteAllTextAsync(file, new string('x', SecretFileRule.MaxBytes), Ct);
        Assert.Equal(SecretFileRule.MaxBytes, (await SecretFileRule.ReadAsync(file, Ct))!.Length);
        await File.WriteAllTextAsync(file, new string('x', SecretFileRule.MaxBytes + 1), Ct);
        Assert.Null(await SecretFileRule.ReadAsync(file, Ct));
        await File.WriteAllTextAsync(file, string.Empty, Ct);
        Assert.Null(await SecretFileRule.ReadAsync(file, Ct));
    }

    [Fact]
    public async Task Many_reads_of_one_file_at_once_all_get_it()
    {
        var file = Write(_folder, "name");

        Assert.All(await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => SecretFileRule.ReadAsync(file, Ct))), text => Assert.Equal("synthetic", text));
    }

    [Fact]
    public async Task What_was_opened_must_be_a_regular_file_at_that_very_path()
    {
        // As if it changed after Find: the file is a link by now, or a folder on the way is.
        var real = Write(_temp.Path, "real", "name");
        var links = Directory.CreateDirectory(Path.Combine(_temp.Path, "swapped")).FullName;
        var (file, folder) = (Path.Combine(links, "file"), Path.Combine(links, "folder"));
        Link(file, real);
        Link(folder, Path.GetDirectoryName(real)!, folder: true);

        Assert.NotNull(await SecretFileRule.ReadAsync(real, Ct));
        Assert.Null(await SecretFileRule.ReadAsync(Path.Combine(folder, "name"), Ct));
        Assert.Null(await SecretFileRule.ReadAsync(file, Ct));
    }

    [Fact]
    public async Task A_named_pipe_is_given_up_on_and_keeps_one_thread_at_most()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Needs mkfifo.");
        var pipe = Path.Combine(_temp.Path, "pipe");
        using (var make = System.Diagnostics.Process.Start("mkfifo", [pipe]))
        {
            await make.WaitForExitAsync(Ct);
            Assert.Equal(0, make.ExitCode);
        }

        // A pipe that's there from the start isn't even opened; one swapped in later is.
        Assert.Null(await SecretFileRule.ReadAsync(pipe, Ct));

        static int Threads() => System.Diagnostics.Process.GetCurrentProcess().Threads.Count;
        var before = Threads();
        for (var i = 0; i < 200; i++)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => SecretFileHandle.OpenAsync(pipe, TimeSpan.FromMilliseconds(10), Ct));
        }

        // The tests beside this one start threads too, so not exactly one more.
        Assert.InRange(Threads() - before, int.MinValue, 100);

        // Once a writer lets the open go on, it's seen for what it is, and a real file there is read again.
        await using (var writer = new FileStream(pipe, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.Null(await SecretFileHandle.OpenAsync(pipe, TimeSpan.FromSeconds(10), Ct));
        }

        File.Delete(pipe);
        await File.WriteAllTextAsync(pipe, "synthetic", Ct);
        Assert.Equal("synthetic", await SecretFileRule.ReadAsync(pipe, Ct));
    }

    [Fact]
    public async Task A_refused_setting_counts_as_missing_and_the_log_names_the_folder_only()
    {
        using var factory = new HomePortFactory();
        var file = Write(_temp.Path, "elsewhere", "name");
        await using var scope = factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await secrets.SetAsync("refused.apiKey", "stored-value", Ct);

        Assert.Null(await secrets.ResolveAsync("refused.apiKey", "file:" + file, Ct));

        var warning = Assert.Single(factory.Logs.Entries, entry => entry.Message.Contains("refused.apiKey", StringComparison.Ordinal));
        Assert.Contains(factory.SecretFilesPath, warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_page_refuses_to_save_such_a_file_and_keeps_one_saved_before()
    {
        using var factory = new HomePortFactory();
        var refused = "file:" + Write(_temp.Path, "elsewhere", "name");
        var allowed = "file:" + Path.Combine(factory.SecretFilesPath, "not-mounted-yet");
        var admin = await factory.AddUserAsync("secret-files-admin", GroupLevels.Admin);
        var caller = new CurrentUser(admin.Id, admin.Username, GroupLevels.Admin, Guid.NewGuid().ToString("N"));
        await factory.UpdateAsync(db =>
        {
            var now = DateTime.UtcNow;
            db.Sessions.Add(new Session { Id = caller.SessionId!, UserId = admin.Id, Created = now, LastSeen = now, Expires = now.AddHours(1) });
            return db.SaveChangesAsync(Ct);
        });
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();

        async Task CheckAsync<T>(string section, Action<T, string> set, Func<T, string> get, Func<T, Task<string?>> save)
            where T : class, new()
        {
            Task<T> SavedAsync() => factory.QueryAsync(db => new SettingsStore(db, TimeProvider.System).GetAsync<T>(section, Ct));

            var settings = await SavedAsync();
            set(settings, refused);
            Assert.Contains(factory.SecretFilesPath, await save(settings), StringComparison.Ordinal);
            Assert.Equal(string.Empty, get(await SavedAsync()));

            set(settings, allowed);
            Assert.Null(await save(settings));
            Assert.Equal(allowed, get(await SavedAsync()));

            // Saved before the rule: it stays, and doesn't stop another change.
            set(settings, refused);
            await factory.UpdateAsync(db => new SettingsStore(db, TimeProvider.System).SaveAsync(section, settings, Ct));
            Assert.Null(await save(settings));
            Assert.Equal(refused, get(await SavedAsync()));
        }

        await CheckAsync<JellyfinSsoSettings>(JellyfinSsoSettings.Section, (s, file) => s.ApiKeyFile = file, s => s.ApiKeyFile,
            s => HomePort.Web.Sso.SsoAdmin.SaveJellyfinAsync(scopes, caller, s, null, Confirmed.Passed, Ct));
        await CheckAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, (s, file) => s.ApiKeyFile = file, s => s.ApiKeyFile,
            s => HomePort.Web.Sso.SsoAdmin.SaveSeerrAsync(scopes, caller, s, null, null, Confirmed.Passed, Ct));
        await CheckAsync<SeerrSsoSettings>(SeerrSsoSettings.Section, (s, file) => s.FallbackPasswordFile = file, s => s.FallbackPasswordFile,
            s => HomePort.Web.Sso.SsoAdmin.SaveSeerrAsync(scopes, caller, s, null, null, Confirmed.Passed, Ct));
        await CheckAsync<OidcProviderSettings>(OidcProviderSettings.SectionFor("keycloak"), (s, file) => s.ClientSecretFile = file, s => s.ClientSecretFile,
            s => OidcAdminActions.SaveProviderAsync(scopes, caller, "keycloak", s, null, Confirmed.Passed, Ct));
        await CheckAsync<MailSettings>(MailSettings.Section, (s, file) => s.PasswordFile = file, s => s.PasswordFile, async s =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return (await MailAdmin.SaveAsync(Confirmed.Call(scope.ServiceProvider, caller), s, null, Ct))?.Message;
        });
        await CheckAsync<ShipSettings>(ShipSettings.Section, (s, file) => s.TokenFile = file, s => s.TokenFile, async s =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return (await ShipAdmin.SaveAsync(Confirmed.Call(scope.ServiceProvider, caller), s, null, Ct))?.Message;
        });
    }

    [Fact]
    public async Task Testing_ship_with_a_refused_file_says_so_and_sends_nothing()
    {
        using var factory = new HomePortFactory();
        var caller = new CurrentUser(1, "admin", GroupLevels.Admin, null);
        await using var scope = factory.Services.CreateAsyncScope();
        var form = new ShipSettings { Url = "https://ship.example.test", TokenFile = "file:" + Write(_temp.Path, "elsewhere", "name") };

        var (ok, message, _) = await ShipAdmin.TestAsync(Confirmed.Call(scope.ServiceProvider, caller), form, null, Ct);

        Assert.False(ok);
        Assert.Contains(factory.SecretFilesPath, message, StringComparison.Ordinal);
    }
}
