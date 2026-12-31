using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using HomePort.Data;
using HomePort.Tests.Backups;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Backups;
using HomePort.Web.Certificates;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Certificates;

/// <summary>Changing HomePort's certificates, where their keys are, and what backups and restores do with them.</summary>
public sealed class CertificatesAdminTests : IDisposable
{
    private readonly MadeCertificates _made = new();
    private readonly TempDirectory _data = new();
    private readonly ManualTimers _clock = new() { StoppedAt = DateTimeOffset.UtcNow };
    private HomePortFactory _factory;

    public CertificatesAdminTests() => _factory = Start();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string TlsFolder => Path.Combine(_data.Path, CertificateFiles.FolderName);

    public void Dispose()
    {
        _factory.Dispose();
        _data.Dispose();
        _made.Dispose();
    }

    [Fact]
    public async Task Only_an_admin_on_the_page_who_confirms_it_is_them_can_change_anything()
    {
        await RequireConfirmationAsync(true);
        var admin = await _factory.AddUserAsync("alex", GroupLevels.Admin);
        var coAdmin = await _factory.AddUserAsync("robin", GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(admin);

        var seen = "//";
        // Every way to change something, by anyone but a confirmed Admin on the page.
        var changes = new Func<AdminCall, string?, Task<AdminError?>>[]
        {
            (call, code) => CertificatesAdmin.RequestAsync(call, "one", "app.example.com", null, code, Ct),
            (call, code) => CertificatesAdmin.AnswerAsync(call, "one", seen, [], code, Ct),
            (call, code) => CertificatesAdmin.AddChainAsync(call, "one", seen, [], code, Ct),
            (call, code) => CertificatesAdmin.CancelRequestAsync(call, "one", seen, code, Ct),
            (call, code) => CertificatesAdmin.RemoveAsync(call, "one", seen, code, Ct),
            (call, code) => CertificatesAdmin.DropPreviousAsync(call, "one", seen, code, Ct),
            (call, code) => CertificatesAdmin.SaveChoicesAsync(call, new Dictionary<string, string?>(), "one", seen, code, Ct),
            async (call, code) =>
            {
                using var certificate = Read(["app.example.com"]);
                return await CertificatesAdmin.SaveAsync(call, "one", certificate, null, code, Ct);
            },
        };
        foreach (var change in changes)
        {
            Assert.Equal("certificates.admin-only", (await RunAsync(change, coAdmin))?.Code);
            Assert.Equal("certificates.admin-only", (await RunAsync(change, admin, AdminVia.Token(1, "agent")))?.Code);
            Assert.Equal("certificates.admin-only", (await RunAsync(change, admin, AdminVia.CommandLine))?.Code);
            Assert.Equal("certificates.admin-only", (await RunAsync(change, admin, AdminVia.SetupToken))?.Code);
            Assert.Equal("stepup.needs-2fa", (await RunAsync(change, admin))?.Code);
        }

        var secret = Totp.NewSecret();
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(PasswordSignIn.TotpSecretName(admin.Id), secret, Ct);
        }

        Assert.Equal("stepup.code", (await RunAsync(changes[0], admin))?.Code);
        Assert.Empty(Files());
        Assert.Empty((await SettingsAsync()).Items);

        var code = Totp.Code(secret, Totp.StepAt(_clock.GetUtcNow()));
        Assert.Null(await RunAsync(changes[0], admin, code: code));
        // The code counts for the next change too, so this gets as far as the certificate that changed meanwhile.
        Assert.Equal("certificates.changed", (await RunAsync(changes[4], admin))?.Code);
        Assert.Single((await SettingsAsync()).Items);
    }

    [Fact]
    public async Task An_added_certificate_is_stored_encrypted_and_its_key_shows_up_nowhere()
    {
        using var leaf = _made.Leaf(["app.example.com"]);
        var keyPem = MadeCertificates.KeyPem(leaf);
        Assert.Null(await AddAsync(null, leaf));

        var item = Assert.Single((await SettingsAsync()).Items);
        Assert.Equal("app-example-com", item.Id);
        Assert.Equal([item.Current!.File + ".key", item.Current.File + ".pem"], Files());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(TlsFolder));
            foreach (var path in Directory.GetFiles(TlsFolder))
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }
        }

        var row = Assert.Single((await OverviewAsync()).Certificates);
        Assert.Equal(CertificateState.Ok, row.State);
        Assert.Equal("Example Intermediate", row.Current!.Issuer);
        var audit = Assert.Single(await _factory.AuditAsync("certificate.install")).Detail!;
        Assert.EndsWith($", SHA-256 {leaf.GetCertHashString(HashAlgorithmName.SHA256).Chunk(2).Select(pair => new string(pair)).Aggregate((all, pair) => $"{all}:{pair}")}", audit, StringComparison.Ordinal);
        Assert.False(HomePort.Web.Admin.Audit.AuditRedaction.LooksSecret(audit));

        // As text or as bytes: not in the page, the log, the database (its write-ahead log too) or any file of the data folder.
        using var admin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("alex", GroupLevels.Admin));
        var page = await admin.GetStringAsync(new Uri("/admin/gate/certificates", UriKind.Relative), Ct);
        Assert.Contains("app-example-com", page, StringComparison.Ordinal);
        Assert.Contains("Not in use now", page, StringComparison.Ordinal);
        var traces = MadeCertificates.Traces(keyPem);
        var key = Convert.FromBase64String(string.Concat(keyPem.Split('\n').Where(line => !line.StartsWith('-')).Select(line => line.Trim())));
        AssertNoTrace(page);
        AssertNoTrace(string.Join('\n', _factory.Logs.Entries.Select(e => e.Message)));
        foreach (var path in Directory.EnumerateFiles(_data.Path, "*", SearchOption.AllDirectories))
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, Ct);
            AssertNoTrace(Encoding.Latin1.GetString(copy.ToArray()));
            // The secret number itself, bytes 36 to 67.
            Assert.Equal(-1, copy.ToArray().AsSpan().IndexOf(key.AsSpan(36, 32)));
        }

        void AssertNoTrace(string text) => Assert.DoesNotContain(traces, trace => text.Contains(trace, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replacing_keeps_the_previous_one_and_removing_deletes_every_key()
    {
        using var first = _made.Leaf(["app.example.com"], days: 10);
        using var second = _made.Leaf(["app.example.com"]);
        using var third = _made.Leaf(["app.example.com", "example.com"]);
        Assert.Null(await AddAsync("app", first));
        Assert.Equal("certificates.id-taken", (await AddAsync("app", second))?.Code);
        Assert.Equal("certificates.already-here", (await AddAsync("again", first))?.Code);
        Assert.Equal("certificates.not-found", (await AddAsync("other", second, replace: true))?.Code);
        Assert.Null(await AddAsync("app", second, replace: true));
        Assert.Null(await AddAsync("app", third, replace: true));

        // The first one's key went when it was no longer the previous one.
        var item = Assert.Single((await SettingsAsync()).Items);
        Assert.Equal((Fingerprint(third), Fingerprint(second)), (item.Current!.Fingerprint, item.Previous!.Fingerprint));
        Assert.Equal(4, Files().Count);
        Assert.Single(await _factory.AuditAsync("certificate.renew"));
        Assert.Equal(2, (await _factory.AuditAsync("certificate.install")).Count);

        // A damaged key file: the previous one steps in.
        var path = Path.Combine(TlsFolder, item.Current.File + ".key");
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        bytes[^5] ^= 1;
        await File.WriteAllBytesAsync(path, bytes, Ct);
        var row = Assert.Single((await OverviewAsync()).Certificates);
        Assert.True(row.UsesPrevious);
        Assert.Equal(CertificateState.NeedsCertificate, row.State);

        Assert.Null(await ChangeAsync(call => CertificatesAdmin.DropPreviousAsync(call, "app", SeenOf("app"), null, Ct)));
        Assert.Equal([item.Current.File + ".key", item.Current.File + ".pem"], Files());
        Assert.Equal("certificates.no-previous", (await ChangeAsync(call => CertificatesAdmin.DropPreviousAsync(call, "app", SeenOf("app"), null, Ct)))?.Code);

        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RemoveAsync(call, "app", SeenOf("app"), null, Ct)));
        Assert.Empty(Files());
        var settings = await SettingsAsync();
        Assert.Empty(settings.Items);
        Assert.Empty(settings.Discard);
    }

    [Fact]
    public async Task Missing_intermediates_are_added_without_a_new_certificate()
    {
        using var first = _made.Leaf(["app.example.com"]);
        using var leaf = _made.Leaf(["app.example.com"]);
        var alone = MadeCertificates.Bytes(leaf.ExportCertificatePem(), MadeCertificates.KeyPem(leaf));
        var full = MadeCertificates.Bytes(leaf.ExportCertificatePem(), _made.Intermediate.ExportCertificatePem(), MadeCertificates.KeyPem(leaf));
        Assert.Null(await AddAsync("app", first));
        Assert.Null(await UploadAsync("app", alone));
        var before = (await SettingsAsync()).Items[0];
        Assert.Single(Chain());
        Assert.Equal("certificates.already-here", (await UploadAsync("app", alone))?.Code);

        // The same certificate with its intermediate: same key, same previous one, no new files.
        var files = Files();
        Assert.Null(await UploadAsync("app", full));
        Assert.Equal(before.Version(), (await SettingsAsync()).Items[0].Version());
        Assert.Equal(files, Files());
        Assert.Equal([leaf.RawData, _made.Intermediate.RawData], Chain());
        Assert.Single(await _factory.AuditAsync("certificate.chain"));
        Assert.Single(await _factory.AuditAsync("certificate.renew"));

        // HomePort doesn't know this authority, so it keeps the longer chain and says why. Nor does it go onto another certificate.
        var kept = await UploadAsync("app", alone);
        Assert.Equal("certificates.chain-kept", kept?.Code);
        Assert.Contains("can't tell", kept!.Message, StringComparison.Ordinal);
        Assert.Equal(2, Chain().Count);
        Assert.Equal("certificates.already-here", (await UploadAsync("app", full))?.Code);
        using var stranger = _made.Leaf(["other.example.com"]);
        Assert.Null(await AddAsync("other", stranger));
        Assert.Equal("certificates.already-here", (await UploadAsync("other", full))?.Code);

        IReadOnlyList<byte[]> Chain() => _factory.Services.GetRequiredService<CertificateFiles>().ReadChain(before.Current!.File);
    }

    [Fact]
    public async Task The_last_chain_to_a_trusted_authority_is_used_even_a_shorter_one()
    {
        using var leaf = _made.Leaf(["app.example.com"]);
        var full = MadeCertificates.Bytes(leaf.ExportCertificatePem(), _made.Intermediate.ExportCertificatePem(), MadeCertificates.KeyPem(leaf));
        var alone = MadeCertificates.Bytes(leaf.ExportCertificatePem(), MadeCertificates.KeyPem(leaf));
        Assert.Null(await UploadAsync("app", full, CertificateTrust.Public));
        var before = (await SettingsAsync()).Items[0];

        // Shorter and incomplete: refused, with the reason.
        var kept = await UploadAsync("app", alone, CertificateTrust.Private);
        Assert.Equal("certificates.chain-kept", kept?.Code);
        Assert.Contains("doesn't lead to an authority", kept!.Message, StringComparison.Ordinal);
        Assert.Equal(2, Chain().Count);

        // Shorter and complete, then the longer one again: each is used as sent, and nothing else changes.
        Assert.Null(await UploadAsync("app", alone, CertificateTrust.Public));
        Assert.Equal([leaf.RawData], Chain());
        Assert.Equal("certificates.already-here", (await UploadAsync("app", alone, CertificateTrust.Public))?.Code);
        Assert.Null(await UploadAsync("app", full, CertificateTrust.Public));
        Assert.Equal([leaf.RawData, _made.Intermediate.RawData], Chain());
        var after = (await SettingsAsync()).Items[0];
        Assert.Equal((before.Version(), CertificateTrust.Public), (after.Version(), after.Current!.Trust));
        Assert.Equal(2, (await _factory.AuditAsync("certificate.chain")).Count);

        IReadOnlyList<byte[]> Chain() => _factory.Services.GetRequiredService<CertificateFiles>().ReadChain(before.Current!.File);
    }

    [Fact]
    public async Task Intermediates_are_added_to_a_certificate_whose_key_only_homeport_has()
    {
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", null, null, Ct)));
        var csr = (await SettingsAsync()).Items[0].Pending!.Csr;
        var leafOnly = _made.Answer(csr).Split("-----END CERTIFICATE-----")[0] + "-----END CERTIFICATE-----\n";
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.AnswerAsync(call, "app", SeenOf("app"), Encoding.ASCII.GetBytes(leafOnly), null, Ct)));
        var file = (await SettingsAsync()).Items[0].Current!.File;
        var store = _factory.Services.GetRequiredService<CertificateFiles>();
        Assert.Single(store.ReadChain(file));

        using var other = _made.Leaf(["other.example.com"]);
        Assert.Equal("certificates.nothing-new", (await AddAsync(other.ExportCertificatePem()))?.Code);
        Assert.Equal("certificates.nothing-new", (await AddAsync(leafOnly))?.Code);
        Assert.Contains("private key", (await AddAsync(_made.Intermediate.ExportCertificatePem() + "\n" + MadeCertificates.KeyPem(other)))!.Message, StringComparison.Ordinal);
        Assert.Single(store.ReadChain(file));

        // Just the intermediate is enough.
        Assert.Null(await AddAsync(_made.Intermediate.ExportCertificatePem()));
        Assert.Equal(2, store.ReadChain(file).Count);
        var row = Assert.Single((await OverviewAsync()).Certificates);
        Assert.Equal((CertificateState.Ok, file), (row.State, row.Current!.File));
        Assert.Null(row.Item.Previous);
        Assert.Equal("certificates.nothing-new", (await AddAsync(_made.Intermediate.ExportCertificatePem()))?.Code);

        Task<AdminError?> AddAsync(string pem) =>
            ChangeAsync(call => CertificatesAdmin.AddChainAsync(call, "app", SeenOf("app"), Encoding.ASCII.GetBytes(pem), null, Ct));
    }

    [Fact]
    public async Task A_page_that_is_out_of_date_deletes_nothing()
    {
        using var first = _made.Leaf(["app.example.com"], days: 10);
        using var second = _made.Leaf(["app.example.com"]);
        using var third = _made.Leaf(["app.example.com"]);
        using var fourth = Read(["app.example.com"]);
        Assert.Null(await AddAsync("app", first));
        Assert.Null(await AddAsync("app", second, replace: true));
        Assert.Null(await RequestAsync(SeenOf("app")));
        var seen = SeenOf("app");

        // Someone else makes a new request and sends it off, or replaces the certificate.
        Assert.Null(await RequestAsync(SeenOf("app")));
        await NothingWorksWithAsync(seen);
        seen = SeenOf("app");
        Assert.Null(await AddAsync("app", third, replace: true));
        await NothingWorksWithAsync(seen);

        async Task NothingWorksWithAsync(string old)
        {
            var (now, files) = (SeenOf("app"), Files());
            var changes = new Func<AdminCall, Task<AdminError?>>[]
            {
                call => CertificatesAdmin.CancelRequestAsync(call, "app", old, null, Ct),
                call => CertificatesAdmin.DropPreviousAsync(call, "app", old, null, Ct),
                call => CertificatesAdmin.RemoveAsync(call, "app", old, null, Ct),
                call => CertificatesAdmin.SaveAsync(call, "app", fourth, old, null, Ct),
                call => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", old, null, Ct),
                call => CertificatesAdmin.AnswerAsync(call, "app", old, [], null, Ct),
                call => CertificatesAdmin.AddChainAsync(call, "app", old, [], null, Ct),
            };
            foreach (var change in changes)
            {
                Assert.Equal(CertificatesAdmin.ChangedCode, (await ChangeAsync(change))?.Code);
            }

            Assert.Equal(now, SeenOf("app"));
            Assert.Equal(files, Files());
        }

        Task<AdminError?> RequestAsync(string old) =>
            ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", old, null, Ct));
    }

    [Fact]
    public async Task Changes_at_the_same_moment_happen_one_after_the_other()
    {
        await RequireConfirmationAsync(false);
        var admin = await _factory.AddUserAsync("alex", GroupLevels.Admin);
        using var client = await _factory.SignedInClientAsync(admin);
        await Confirmed.ForHoursAsync(_factory.Services, await CallerAsync(admin), Ct);
        Assert.Null(await RunAsync((call, _) => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", null, null, Ct), admin));
        for (var round = 0; round < 5; round++)
        {
            if ((await SettingsAsync()).Items[0].Pending is null)
            {
                Assert.Null(await RunAsync((call, _) => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", SeenOf("app"), null, Ct), admin));
            }

            var (seen, answer) = (SeenOf("app"), Encoding.ASCII.GetBytes(_made.Answer((await SettingsAsync()).Items[0].Pending!.Csr)));
            var results = await Task.WhenAll(
                Task.Run(() => RunAsync((call, _) => CertificatesAdmin.AnswerAsync(call, "app", seen, answer, null, Ct), admin), Ct),
                Task.Run(() => RunAsync((call, _) => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", seen, null, Ct), admin), Ct),
                Task.Run(() => RunAsync((call, _) => CertificatesAdmin.CancelRequestAsync(call, "app", seen, null, Ct), admin), Ct));
            await CleanAsync();

            // One of them won, the others saw that, and whatever is left has its key.
            Assert.Single(results, error => error is null);
            var item = (await SettingsAsync()).Items.SingleOrDefault();
            if (item is null)
            {
                Assert.Null(await RunAsync((call, _) => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", null, null, Ct), admin));
                continue;
            }

            var store = _factory.Services.GetRequiredService<CertificateFiles>();
            Assert.All(item.Files(), file => Assert.NotNull(store.ReadKey(file)));
        }
    }

    [Fact]
    public async Task Two_certificates_files_cannot_stand_in_for_each_other()
    {
        using var one = _made.Leaf(["app.example.com"]);
        using var two = _made.Leaf(["app.example.com"]);
        Assert.Null(await AddAsync("one", one));
        Assert.Null(await AddAsync("two", two));
        var (first, second) = ((await SettingsAsync()).Items[0].Current!.File, (await SettingsAsync()).Items[1].Current!.File);
        foreach (var suffix in new[] { ".key", ".pem" })
        {
            File.Copy(Path.Combine(TlsFolder, first + suffix), Path.Combine(TlsFolder, second + suffix), overwrite: true);
        }

        var rows = (await OverviewAsync()).Certificates;
        Assert.Equal([CertificateState.Ok, CertificateState.NeedsCertificate], rows.Select(r => r.State));
    }

    [Fact]
    public async Task A_signing_request_is_answered_only_by_its_own_certificate()
    {
        Assert.Equal("certificates.invalid-names", (await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, null, "https://example.com", null, null, Ct)))?.Code);
        Assert.Equal("certificates.invalid-id", (await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "../keys", "example.com", null, null, Ct)))?.Code);
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, null, "*.example.com example.com", null, null, Ct)));
        var item = Assert.Single((await SettingsAsync()).Items);
        var pending = item.Pending!;
        Assert.Equal("wildcard-example-com", item.Id);
        Assert.Equal([pending.File + ".key"], Files());
        Assert.Equal(CertificateState.Pending, Assert.Single((await OverviewAsync()).Certificates).State);

        // The request lists exactly the names, and proves it holds the key.
        var request = CertificateRequest.LoadSigningRequestPem(pending.Csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
        Assert.Equal(["*.example.com", "example.com"], request.CertificateExtensions.OfType<X509SubjectAlternativeNameExtension>().Single().EnumerateDnsNames());

        using var stranger = _made.Leaf(["*.example.com", "example.com"]);
        Assert.Equal("certificates.invalid-chain", (await AnswerAsync("//" + pending.File, stranger.ExportCertificatePem()))?.Code);
        Assert.Equal("certificates.names-mismatch", (await AnswerAsync("//" + pending.File, _made.Answer(pending.Csr, ["example.com"])))?.Code);
        Assert.Equal(CertificatesAdmin.ChangedCode, (await AnswerAsync("//" + CertificateFiles.NewName(), _made.Answer(pending.Csr)))?.Code);
        Assert.Contains("private key", (await AnswerAsync("//" + pending.File, MadeCertificates.KeyPem(stranger) + _made.Answer(pending.Csr)))!.Message, StringComparison.Ordinal);
        Assert.NotNull((await SettingsAsync()).Items[0].Pending);

        // An authority may add a name.
        Assert.Null(await AnswerAsync("//" + pending.File, _made.Answer(pending.Csr, ["example.com", "*.example.com", "www.example.com"])));
        var row = Assert.Single((await OverviewAsync()).Certificates);
        Assert.Equal(CertificateState.Ok, row.State);
        Assert.Null(row.Item.Pending);
        Assert.Equal(pending.File, row.Current!.File);
        Assert.Equal(2, Files().Count);

        Task<AdminError?> AnswerAsync(string seen, string pem) =>
            ChangeAsync(call => CertificatesAdmin.AnswerAsync(call, "wildcard-example-com", seen, Encoding.ASCII.GetBytes(pem), null, Ct));
    }

    [Fact]
    public async Task A_new_request_replaces_the_one_waiting_and_old_ones_run_out_with_their_keys()
    {
        using var leaf = _made.Leaf(["app.example.com"]);
        Assert.Null(await AddAsync("app", leaf));
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", SeenOf("app"), null, Ct)));
        var old = (await SettingsAsync()).Items[0].Pending!.File;
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", SeenOf("app"), null, Ct)));
        Assert.DoesNotContain(old + ".key", Files());
        Assert.Equal(3, Files().Count);
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "fresh", "fresh.example.com", null, null, Ct)));

        // The certificate in use carries on; a request with nothing else goes with its entry.
        Assert.Equal([CertificateState.Ok, CertificateState.Pending], (await OverviewAsync()).Certificates.Select(r => r.State));
        await SettingsAsync(settings => settings.Items.ForEach(item => item.Pending!.Expires = _clock.GetUtcNow().UtcDateTime));
        await CleanAsync();
        var item = Assert.Single((await SettingsAsync()).Items);
        Assert.Null(item.Pending);
        Assert.Equal([item.Current!.File + ".key", item.Current.File + ".pem"], Files());
        Assert.Equal(2, (await _factory.AuditAsync("certificate.request-expired")).Count);
    }

    [Fact]
    public async Task Leftovers_of_a_crash_go_but_files_the_database_does_not_know_are_kept_a_while()
    {
        using var leaf = _made.Leaf(["app.example.com"]);
        Assert.Null(await AddAsync("app", leaf));
        var known = Files();
        var unknown = CertificateFiles.NewName();
        await File.WriteAllTextAsync(Path.Combine(TlsFolder, unknown + ".key"), "x", Ct);
        await File.WriteAllTextAsync(Path.Combine(TlsFolder, ".new-" + CertificateFiles.NewName()), "x", Ct);
        await File.WriteAllTextAsync(Path.Combine(TlsFolder, "readme.txt"), "not HomePort's", Ct);

        await CleanAsync();
        Assert.Equal([.. known, "readme.txt"], Files());
        Assert.Equal(1, Assert.Single((await OverviewAsync()).Aside).Count);
        var aside = Path.Combine(TlsFolder, _clock.GetUtcNow().ToString("'aside-'yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), unknown + ".key");
        Assert.True(File.Exists(aside));
        for (var day = 1; day < CertificateHousekeeping.UnknownDays; day++)
        {
            _clock.Advance(TimeSpan.FromDays(1));
            await CleanAsync();
            await CleanAsync();
        }

        Assert.True(File.Exists(aside));
        _clock.Advance(TimeSpan.FromDays(1));
        await CleanAsync();
        Assert.False(File.Exists(aside));
        Assert.Empty((await OverviewAsync()).Aside);
        Assert.Equal([.. known, "readme.txt"], Files());

        // A mark on a key that's in use never deletes it.
        await SettingsAsync(settings => settings.Discard[settings.Items[0].Current!.File] = DateTime.UnixEpoch);
        await CleanAsync();
        Assert.Equal([.. known, "readme.txt"], Files());
        Assert.Empty((await SettingsAsync()).Discard);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("cancelled")]
    [InlineData("replaced")]
    [InlineData("discarded long ago")]
    public async Task A_restore_never_costs_a_certificate_its_key_when_it_is_undone(string then)
    {
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", null, null, Ct)));
        var csr = (await SettingsAsync()).Items[0].Pending!.Csr;
        var backup = await JsonAsync();
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.AnswerAsync(call, "app", SeenOf("app"), Encoding.ASCII.GetBytes(_made.Answer(csr)), null, Ct)));
        var latest = await JsonAsync();
        var files = Files();

        // An older backup, from while the request was waiting, comes back a good while later. Then it's undone.
        _clock.Advance(TimeSpan.FromDays(40));
        await JsonAsync(backup);
        await SettingsAsync(settings =>
        {
            settings.Items[0].Pending!.Expires = then == "expired" ? _clock.GetUtcNow().UtcDateTime : _clock.GetUtcNow().UtcDateTime.AddDays(1);
            if (then == "discarded long ago")
            {
                settings.Discard[settings.Items[0].Pending!.File] = _clock.GetUtcNow().UtcDateTime.AddDays(-20);
                settings.Items.Clear();
            }
        });
        if (then == "cancelled")
        {
            Assert.Null(await ChangeAsync(call => CertificatesAdmin.CancelRequestAsync(call, "app", SeenOf("app"), null, Ct)));
        }
        else if (then == "replaced")
        {
            Assert.Null(await ChangeAsync(call => CertificatesAdmin.RequestAsync(call, "app", "app.example.com", SeenOf("app"), null, Ct)));
        }

        await CleanAsync();
        Assert.Empty(files.Intersect(Files()));
        await JsonAsync(latest);
        await CleanAsync();
        Assert.Empty(files.Except(Files()));
        Assert.NotNull(Assert.Single((await OverviewAsync()).Certificates).Current);

        async Task<string> JsonAsync(string? json = null)
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var row = await db.Settings.SingleAsync(s => s.Name == CertificateSettings.Section, Ct);
            row.Json = json ?? row.Json;
            await db.SaveChangesAsync(Ct);
            return row.Json;
        }
    }

    [Theory]
    [InlineData(400, -400)]
    [InlineData(-4000, 4000)]
    [InlineData(-400, 800)]
    public async Task A_clock_that_is_wrong_for_a_while_never_costs_a_moved_key(int first, int then)
    {
        using var leaf = _made.Leaf(["app.example.com"]);
        Assert.Null(await AddAsync("app", leaf));
        var known = Files();
        var latest = await SettingsAsync();
        // Two keys, one moved while the clock is right and one while it's wrong.
        var (early, late) = (CertificateFiles.NewName() + ".key", CertificateFiles.NewName() + ".key");
        await File.WriteAllTextAsync(Path.Combine(TlsFolder, early), "x", Ct);
        await SettingsAsync(settings => settings.Items.Clear());
        await CleanAsync();
        _clock.Advance(TimeSpan.FromDays(first));
        await File.WriteAllTextAsync(Path.Combine(TlsFolder, late), "x", Ct);
        await CleanAsync();
        await CleanAsync();
        _clock.Advance(TimeSpan.FromDays(then));
        await CleanAsync();
        await CleanAsync();
        Assert.Equal(3, Directory.EnumerateFiles(TlsFolder, "*.key", SearchOption.AllDirectories).Count());

        await SettingsAsync(settings => settings.Items = latest.Items);
        await CleanAsync();
        Assert.Equal(known, Files());
    }

    [Fact]
    public async Task An_intermediate_that_continues_the_stored_chain_is_added_by_itself()
    {
        using var two = MadeCertificates.Authority("CN=Example Two");
        using var one = MadeCertificates.Authority("CN=Example One", two);
        using var oldOne = MadeCertificates.Authority("CN=Example One", two);
        using var leaf = _made.Leaf(["app.example.com"], signer: one);
        Assert.Null(await UploadAsync("app", MadeCertificates.Bytes(leaf.ExportCertificatePem(), one.ExportCertificatePem(), MadeCertificates.KeyPem(leaf))));
        var file = (await SettingsAsync()).Items[0].Current!.File;

        Assert.Null(await AddAsync(two));
        Assert.Equal([leaf.RawData, one.RawData, two.RawData], _factory.Services.GetRequiredService<CertificateFiles>().ReadChain(file));

        // The one from before the authority renewed it: right name, wrong key.
        var refused = await AddAsync(oldOne);
        Assert.Equal("certificates.invalid-chain", refused?.Code);
        Assert.Contains("didn't sign", refused!.Message, StringComparison.Ordinal);
        Assert.Equal(3, _factory.Services.GetRequiredService<CertificateFiles>().ReadChain(file).Count);

        Task<AdminError?> AddAsync(X509Certificate2 intermediate) => ChangeAsync(call =>
            CertificatesAdmin.AddChainAsync(call, "app", SeenOf("app"), MadeCertificates.Bytes(intermediate.ExportCertificatePem()), null, Ct));
    }

    [Fact]
    public async Task File_names_from_a_tampered_database_never_leave_the_folder()
    {
        using var leaf = _made.Leaf(["app.example.com"]);
        Assert.Null(await AddAsync("app", leaf));
        var outside = Path.Combine(_data.Path, "precious.key");
        await File.WriteAllTextAsync(outside, "keep", Ct);
        await SettingsAsync(settings =>
        {
            settings.Items[0].Previous = new CertificateVersion { File = "../precious" };
            settings.Items[0].Pending = new CertificateRequested { File = "..\\precious", Expires = DateTime.UnixEpoch };
            settings.Discard["../precious"] = DateTime.UnixEpoch;
        });

        _ = await OverviewAsync();
        await CleanAsync();
        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RemoveAsync(call, "app", SeenOf("app"), null, Ct)));

        Assert.Equal("keep", await File.ReadAllTextAsync(outside, Ct));
        Assert.Throws<ArgumentException>(() => _factory.Services.GetRequiredService<CertificateFiles>().SaveKey("../precious", [1]));
    }

    [Fact]
    public async Task A_choice_must_cover_its_name_and_goes_with_its_certificate()
    {
        using var home = _made.Leaf(["homepage.example.com"]);
        using var wildcard = _made.Leaf(["*.example.com"], days: 20);
        using var other = _made.Leaf(["other.example.net"]);
        Assert.Null(await AddAsync("home", home));
        Assert.Null(await AddAsync("wildcard", wildcard));
        Assert.Null(await AddAsync("other", other));
        Assert.Equal(["homepage.example.com", "test.example.com"], (await OverviewAsync()).Names.Select(n => n.Name));

        Assert.Equal("certificates.not-covered", (await ChooseAsync("homepage.example.com", "other"))?.Code);
        Assert.Equal("certificates.unknown-name", (await ChooseAsync("elsewhere.example.com", "wildcard"))?.Code);
        Assert.Equal("certificates.not-found", (await ChooseAsync("homepage.example.com", "nothing"))?.Code);
        Assert.Equal("certificates.not-found", (await ChooseAsync("homepage.example.com", null, "nothing"))?.Code);
        Assert.Null(await ChooseAsync("homepage.example.com", "wildcard", "wildcard"));
        var names = (await OverviewAsync()).Names;
        Assert.Equal([("wildcard", ChoiceReason.Chosen), ("wildcard", ChoiceReason.Default)], names.Select(n => (n.Id!, n.Reason)));

        // From a page that didn't show those choices yet.
        Assert.Equal(CertificatesAdmin.ChangedCode, (await ChangeAsync(call =>
            CertificatesAdmin.SaveChoicesAsync(call, new Dictionary<string, string?>(), null, string.Empty, null, Ct)))?.Code);

        Assert.Null(await ChangeAsync(call => CertificatesAdmin.RemoveAsync(call, "wildcard", SeenOf("wildcard"), null, Ct)));
        names = (await OverviewAsync()).Names;
        Assert.Equal([("home", ChoiceReason.OnlyOne), (null, ChoiceReason.None)], names.Select(n => (n.Id, n.Reason)));
        Assert.False(names[0].Overruled);

        Task<AdminError?> ChooseAsync(string name, string? id, string? first = null) =>
            ChangeAsync(call => CertificatesAdmin.SaveChoicesAsync(call, new Dictionary<string, string?> { [name] = id }, first, ChoicesSeen(), null, Ct));
    }

    [Theory]
    [InlineData("https://homepage.example.com/admin", true)]
    [InlineData("http://localhost:8080/admin", true)]
    [InlineData("http://127.0.0.1:8080/", true)]
    [InlineData("http://homepage.example.com/admin", false)]
    [InlineData("http://192.168.1.5:8080/", false)]
    [InlineData("http://localhost.example.com/", false)]
    public void A_private_key_is_only_taken_over_https_or_on_this_computer(string address, bool allowed) =>
        Assert.Equal(allowed, CertificatesAdmin.MaySendKeys(new Uri(address)));

    [Fact]
    public async Task A_co_admin_cannot_open_the_page()
    {
        using var coAdmin = await _factory.SignedInClientAsync(await _factory.AddUserAsync("robin", GroupLevels.CoAdmin));
        using var refused = await coAdmin.GetAsync(new Uri("/admin/gate/certificates", UriKind.Relative), Ct);
        Assert.False(refused.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Exports_leave_the_keys_out_and_a_restore_leaves_them_in_place()
    {
        using var leaf = _made.Leaf(["app.example.com"]);
        Assert.Null(await AddAsync("app", leaf));
        Assert.DoesNotContain(BackupArchive.CollectFiles(_data.Path, includeKeyRing: true), file => file.Source.StartsWith(TlsFolder, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(BackupArchive.FileFolders, folder => folder.StartsWith(CertificateFiles.FolderName, StringComparison.OrdinalIgnoreCase));
        var name = CertificateFiles.NewName();
        Assert.False(BackupArchive.IsAllowedPath($"tls/{name}.key"));
        Assert.False(BackupArchive.IsAllowedPath($"certs/../tls/{name}.key"));

        var archive = await ArchiveAsync();

        // Added after the export: the restored database doesn't know it, but its key is only moved aside.
        using var later = _made.Leaf(["later.example.com"]);
        Assert.Null(await AddAsync("later", later));
        var files = Names();
        await RestoreAsync(archive);

        Assert.Equal(files, Names());
        var row = Assert.Single((await OverviewAsync()).Certificates);
        Assert.Equal(("app", CertificateState.Ok), (row.Item.Id, row.State));
        await CleanAsync();
        Assert.Equal(files, Names());
        Assert.Equal(2, Files().Count);
        Assert.False(Directory.EnumerateDirectories(Path.Combine(_data.Path, BackupFolders.PreviousFolderName), CertificateFiles.FolderName, SearchOption.AllDirectories).Any());

        // On a new server the keys aren't there: the certificate is known but has to be added again, which works.
        Directory.Delete(TlsFolder, recursive: true);
        row = Assert.Single((await OverviewAsync()).Certificates);
        Assert.Equal(CertificateState.NeedsCertificate, row.State);
        await CleanAsync();
        Assert.Null(await AddAsync("app", leaf, replace: true));
        row = Assert.Single((await OverviewAsync()).Certificates);
        Assert.Equal(CertificateState.Ok, row.State);
        Assert.Null(row.Item.Previous);

        List<string> Names() => [.. Directory.EnumerateFiles(TlsFolder, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OfType<string>().Where(name => name != "days").Order(StringComparer.Ordinal)];
    }

    private HomePortFactory Start() => new()
    {
        DataFolder = _data.Path,
        Settings = [("HomePort:PublicUrl", "https://homepage.example.com"), ("HomePort:AdditionalHosts:0", "test.example.com")],
        TestServices = services => services.AddSingleton<TimeProvider>(_clock),
    };

    private async Task<byte[]> ArchiveAsync()
    {
        var copy = Path.Combine(_data.Path, "archive.db");
        await HomePort.Web.Compat.DatabaseBackups.BackUpAsync(_factory.DatabasePath, copy, TimeProvider.System, Ct);
        using var archive = new MemoryStream();
        await BackupArchive.WriteAsync(archive, "synthetic passphrase for tests", copy, BackupArchive.CollectFiles(_data.Path, includeKeyRing: true),
            new BackupManifest { Created = DateTime.UtcNow, HomePortVersion = "test" }, Ct, BackupCrypto.MinIterations);
        File.Delete(copy);
        return archive.ToArray();
    }

    private async Task RestoreAsync(byte[] archive)
    {
        var user = await _factory.AddUserAsync("restorer", GroupLevels.Admin);
        using (await _factory.SignedInClientAsync(user))
        {
        }

        var session = await _factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
        var admin = new CurrentUser(user.Id, user.Username, GroupLevels.Admin, session);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            using var upload = new RestoreUpload(_data.Path);
            await upload.SaveAsync(new MemoryStream(archive), Ct);
            Assert.Null((await BackupsAdmin.OpenAsync(scope.ServiceProvider, admin, upload, "synthetic passphrase for tests", Ct)).Error);
            var (report, error) = await BackupsAdmin.RehearseAsync(scope.ServiceProvider, admin, upload, Ct);
            Assert.Null(error);
            Assert.True(report!.Passed, string.Join(' ', report.Problems));
            Assert.Null((await BackupsAdmin.StageAsync(scope.ServiceProvider, admin, upload, Confirmed.Again(scope.ServiceProvider, admin), Ct)).Error);
        }

        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _factory = Start();
        Assert.True(_factory.Services.GetRequiredService<RestoreOutcomes>().Last!.Applied);
        // The round at the start notes the day in the aside- folder, over a temporary file. This one waits for it and has nothing left to write.
        await CleanAsync();
    }

    private async Task<AdminError?> AddAsync(string? id, X509Certificate2 leaf, bool replace = false)
    {
        var (certificate, problem) = CertificateReader.Read(
            MadeCertificates.Bytes(leaf.ExportCertificatePem(), _made.Intermediate.ExportCertificatePem(), MadeCertificates.KeyPem(leaf)), null, null, DateTime.UtcNow);
        using (certificate)
        {
            Assert.Null(problem);
            return await ChangeAsync(call => CertificatesAdmin.SaveAsync(call, id, certificate!, replace ? SeenOf(id!) : null, null, Ct));
        }
    }

    private async Task<AdminError?> UploadAsync(string id, byte[] file, string? trust = null)
    {
        using var certificate = CertificateReader.Read(file, null, null, DateTime.UtcNow).Certificate;
        // As if this system knew the authority: a test can't put its own root in the system's list.
        certificate!.Facts.Trust = trust ?? certificate.Facts.Trust;
        var seen = ReadSettings().Find(id)?.Version();
        return await ChangeAsync(call => CertificatesAdmin.SaveAsync(call, id, certificate, seen, null, Ct));
    }

    /// <summary>What a page that was just loaded shows.</summary>
    private string SeenOf(string id) => ReadSettings().Find(id)?.Version() ?? "//";

    private string ChoicesSeen() => ReadSettings().ChoicesVersion();

    private CertificateSettings ReadSettings()
    {
        using var scope = _factory.Services.CreateScope();
        var row = scope.ServiceProvider.GetRequiredService<HomePortDb>().Settings.AsNoTracking().SingleOrDefault(s => s.Name == CertificateSettings.Section);
        return row is null ? new CertificateSettings() : System.Text.Json.JsonSerializer.Deserialize<CertificateSettings>(row.Json, System.Text.Json.JsonSerializerOptions.Web)!;
    }

    private ReadCertificate Read(string[] names)
    {
        using var leaf = _made.Leaf(names);
        return CertificateReader.Read(MadeCertificates.Bytes(leaf.ExportCertificatePem(), MadeCertificates.KeyPem(leaf)), null, null, DateTime.UtcNow).Certificate!;
    }

    /// <summary>A change as the page makes it, with asking to confirm turned off, then the clean-up after it.</summary>
    private async Task<AdminError?> ChangeAsync(Func<AdminCall, Task<AdminError?>> change)
    {
        await RequireConfirmationAsync(false);
        var user = await _factory.QueryAsync(db => db.Users.FirstOrDefaultAsync(u => u.Username == "admin", Ct)) ?? await _factory.AddUserAsync("admin", GroupLevels.Admin);
        var error = await RunAsync((call, _) => change(call with { Confirmation = Confirmed.Passed }), user);
        await CleanAsync();
        return error;
    }

    private async Task<AdminError?> RunAsync(Func<AdminCall, string?, Task<AdminError?>> change, User user, AdminVia? via = null, string? code = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var call = new AdminCall(scope.ServiceProvider, await CallerAsync(user), via ?? AdminVia.Page);
        return await AdminWrite.RunAsync(call.Db, () => change(call, code), Ct);
    }

    // In their own session where a test signed them in.
    private async Task<CurrentUser> CallerAsync(User user) =>
        new(user.Id, user.Username, user.GroupId, await _factory.QueryAsync(db => db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).FirstOrDefaultAsync(Ct)) ?? "certificates-page");

    private async Task RequireConfirmationAsync(bool required)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = required }, Ct);
    }

    private Task CleanAsync() => _factory.Services.GetRequiredService<CertificateHousekeeping>().RunAsync(Ct);

    private async Task<CertificateOverview> OverviewAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await CertificateOverview.ReadAsync(scope.ServiceProvider, Ct);
    }

    private async Task<CertificateSettings> SettingsAsync(Action<CertificateSettings>? change = null)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var settings = await store.GetAsync<CertificateSettings>(CertificateSettings.Section, Ct);
        if (change is not null)
        {
            change(settings);
            await store.SaveAsync(CertificateSettings.Section, settings, Ct);
        }

        return settings;
    }

    private List<string> Files() =>
        Directory.Exists(TlsFolder) ? [.. Directory.EnumerateFiles(TlsFolder).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)] : [];

    private static string Fingerprint(X509Certificate2 certificate) => Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));
}
