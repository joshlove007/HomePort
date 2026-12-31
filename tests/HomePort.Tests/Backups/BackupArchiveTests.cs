using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Web.Backups;

namespace HomePort.Tests.Backups;

/// <summary>The archive format on its own: encryption, tampering and the strict layout check.</summary>
public sealed class BackupArchiveTests
{
    private const string Passphrase = "synthetic passphrase for tests";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_archive_round_trips_and_a_wrong_passphrase_is_told_apart_from_damage()
    {
        using var temp = new TempDirectory();
        var archive = await WriteAsync(temp, ("images/tabs/upload-logo.png", "synthetic image"u8.ToArray()));

        var target = Directory.CreateDirectory(Path.Combine(temp.Path, "out")).FullName;
        var manifest = await BackupArchive.ExtractAsync(new MemoryStream(archive), Passphrase, target, Ct);
        Assert.Equal(["database/homeport.db", "images/tabs/upload-logo.png"], manifest.Files.Select(f => f.Path));
        Assert.Equal("synthetic image", await File.ReadAllTextAsync(Path.Combine(target, "images", "tabs", "upload-logo.png"), Ct));
        Assert.False(manifest.IncludesKeyRing);

        var wrong = await Assert.ThrowsAsync<BackupArchiveException>(() =>
            BackupArchive.ExtractAsync(new MemoryStream(archive), "not the passphrase", Fresh(temp), Ct));
        Assert.True(wrong.WrongPassphrase);
        Assert.DoesNotContain(Passphrase, wrong.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_passphrase_opens_the_archive_however_its_accents_are_written()
    {
        const string Joined = "passphrase caf\u00e9 for tests";
        const string Apart = "passphrase cafe\u0301 for tests";
        using var output = new MemoryStream();
        using (var encrypted = BackupCrypto.Encrypt(output, Apart, BackupCrypto.MinIterations))
        {
            encrypted.Write("synthetic"u8);
        }

        foreach (var typed in (string[])[Joined, Apart])
        {
            using var opened = new StreamReader(BackupCrypto.Decrypt(new MemoryStream(output.ToArray()), typed));
            Assert.Equal("synthetic", opened.ReadToEnd());
        }

        // An earlier version used the passphrase as it was typed: the same header with that key's check, and one chunk.
        var header = output.ToArray()[..BackupCrypto.HeaderSize];
        var secret = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Apart), header[14..30], BackupCrypto.MinIterations, HashAlgorithmName.SHA256, 32);
        HKDF.Expand(HashAlgorithmName.SHA256, secret, 16, "HomePort backup v1 passphrase check"u8.ToArray()).CopyTo(header, 41);
        var chunk = new byte["synthetic"u8.Length];
        var tag = new byte[BackupCrypto.TagSize];
        using (var aes = new AesGcm(HKDF.Expand(HashAlgorithmName.SHA256, secret, 32, "HomePort backup v1 aes-256-gcm"u8.ToArray()), tag.Length))
        {
            aes.Encrypt([.. header[30..37], 0, 0, 0, 0, 1], "synthetic"u8, chunk, tag, header);
        }

        byte[] earlier = [.. header, .. chunk, .. tag];
        using var old = new StreamReader(BackupCrypto.Decrypt(new MemoryStream(earlier), Apart));
        Assert.Equal("synthetic", old.ReadToEnd());
        Assert.True(Assert.Throws<BackupArchiveException>(() => BackupCrypto.Decrypt(new MemoryStream(earlier), Joined)).WrongPassphrase);
    }

    [Fact]
    public async Task A_changed_or_cut_short_archive_is_refused()
    {
        using var temp = new TempDirectory();

        // Incompressible, so the payload spans two chunks.
        var archive = await WriteAsync(temp, ("images/avatars/upload-big.png", System.Security.Cryptography.RandomNumberGenerator.GetBytes(BackupCrypto.ChunkSize + 4096)));
        Assert.True(archive.Length > BackupCrypto.HeaderSize + BackupCrypto.ChunkSize + BackupCrypto.TagSize);

        var flipped = (byte[])archive.Clone();
        flipped[BackupCrypto.HeaderSize + 100] ^= 0x01;
        var lastFlipped = (byte[])archive.Clone();
        lastFlipped[^3] ^= 0x80;
        var header = (byte[])archive.Clone();
        header[40] ^= 0x01;
        byte[][] damaged =
        [
            flipped,
            lastFlipped,
            header,
            archive[..^5],
            archive[..(BackupCrypto.HeaderSize + BackupCrypto.ChunkSize + BackupCrypto.TagSize)],
            [.. archive, 0x00],
        ];

        foreach (var copy in damaged)
        {
            var refused = await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.ExtractAsync(new MemoryStream(copy), Passphrase, Fresh(temp), Ct));
            Assert.False(refused.WrongPassphrase);
        }

        await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.ExtractAsync(new MemoryStream("not an archive"u8.ToArray()), Passphrase, Fresh(temp), Ct));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("images/tabs/../../escape.txt")]
    [InlineData("/escape.txt")]
    [InlineData("images\\tabs\\escape.txt")]
    [InlineData("images/tabs/.hidden")]
    [InlineData("images/tabs/sub/escape.png")]
    [InlineData("keys/anything.xml")]
    [InlineData("database/other.db")]
    [InlineData("images/tabs/con.png")]
    [InlineData("escape.txt")]
    public async Task Entries_outside_the_layout_are_refused_and_nothing_lands_outside_the_target(string name)
    {
        using var temp = new TempDirectory();
        var archive = Craft([("database/homeport.db", "db"u8.ToArray()), (name, "payload"u8.ToArray())]);
        var target = Fresh(temp);

        await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.ExtractAsync(new MemoryStream(archive), Passphrase, target, Ct));

        Assert.Empty(Directory.EnumerateFiles(temp.Path, "escape*", SearchOption.AllDirectories));
        Assert.False(BackupArchive.IsAllowedPath(name));
    }

    [Fact]
    public async Task Links_duplicates_files_after_the_manifest_and_files_missing_from_it_are_refused()
    {
        using var temp = new TempDirectory();
        var link = Craft([("database/homeport.db", "db"u8.ToArray())], tar =>
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "images/tabs/link.png") { LinkName = "/etc/passwd" }));
        var duplicate = Craft([("database/homeport.db", "db"u8.ToArray()), ("images/tabs/a.png", "1"u8.ToArray()), ("images/tabs/A.png", "2"u8.ToArray())]);
        var afterManifest = Craft([("database/homeport.db", "db"u8.ToArray())], tar => Add(tar, "images/tabs/late.png", "late"u8.ToArray()));
        var unlisted = Craft([("database/homeport.db", "db"u8.ToArray()), ("images/tabs/a.png", "1"u8.ToArray())], listed: ["database/homeport.db"]);
        var noDatabase = Craft([("images/tabs/a.png", "1"u8.ToArray())]);
        var listedTwice = Craft([("database/homeport.db", "db"u8.ToArray())],
            manifestFiles: [new BackupManifestFile("database/homeport.db", 2), new BackupManifestFile("Database/Homeport.db", 2)]);

        foreach (var archive in new[] { link, duplicate, afterManifest, unlisted, noDatabase, listedTwice })
        {
            await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.ExtractAsync(new MemoryStream(archive), Passphrase, Fresh(temp), Ct));
        }

        Assert.True(BackupArchive.IsAllowedPath("keys/key-0f8fad5b-d9cb-469f-a165-70867728950e.xml"));
        Assert.True(BackupArchive.IsAllowedPath("keys/" + HomePort.Web.Auth.Oidc.EntraCertificate.FileName));
    }

    [Fact]
    public async Task Too_many_entries_or_too_many_bytes_are_refused_before_they_fill_the_disk()
    {
        using var temp = new TempDirectory();
        var many = Craft([("database/homeport.db", "db"u8.ToArray()), .. Enumerable.Range(0, 5).Select(i => ($"images/tabs/f{i}.png", "x"u8.ToArray()))]);

        // A megabyte of zeros compresses to almost nothing: the limit counts what it unpacks to.
        var bomb = Craft([("database/homeport.db", new byte[1024 * 1024])]);
        Assert.True(bomb.Length < 16 * 1024);

        await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.ExtractAsync(new MemoryStream(many), Passphrase, Fresh(temp), Ct, maxEntries: 3));
        await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.ExtractAsync(new MemoryStream(bomb), Passphrase, Fresh(temp), Ct, maxBytes: 64 * 1024));
        Assert.DoesNotContain(Directory.EnumerateFiles(temp.Path, "*", SearchOption.AllDirectories), f => new FileInfo(f).Length > 64 * 1024);
    }

    [Fact]
    public async Task An_entra_certificate_far_larger_than_one_is_refused_while_unpacking()
    {
        using var temp = new TempDirectory();
        var certificate = "keys/" + HomePort.Web.Auth.Oidc.EntraCertificate.FileName;
        var fits = Craft([("database/homeport.db", "db"u8.ToArray()), (certificate, new byte[ArchiveSecrets.MaxCertificateBytes])], includesKeyRing: true);
        var huge = Craft([("database/homeport.db", "db"u8.ToArray()), (certificate, new byte[ArchiveSecrets.MaxCertificateBytes + 1])], includesKeyRing: true);

        await BackupArchive.ExtractAsync(new MemoryStream(fits), Passphrase, Fresh(temp), Ct);
        var target = Fresh(temp);
        var refused = await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.ExtractAsync(new MemoryStream(huge), Passphrase, target, Ct));

        Assert.Contains("certificate", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(target, "keys", HomePort.Web.Auth.Oidc.EntraCertificate.FileName)));

        // And an export doesn't offer one a restore would refuse.
        var database = Path.Combine(temp.Path, "source.db");
        var big = Path.Combine(temp.Path, "big.protected");
        await File.WriteAllTextAsync(database, "not really a database", Ct);
        await File.WriteAllBytesAsync(big, new byte[ArchiveSecrets.MaxCertificateBytes + 1], Ct);
        var export = await Assert.ThrowsAsync<BackupArchiveException>(() => BackupArchive.WriteAsync(new MemoryStream(), Passphrase, database, [(certificate, big)],
            new BackupManifest { Created = DateTime.UtcNow, HomePortVersion = "test" }, Ct, BackupCrypto.MinIterations));
        Assert.Contains("try again", export.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_writer_refuses_what_the_reader_would_a_manifest_over_its_cap_or_over_the_byte_budget()
    {
        using var temp = new TempDirectory();
        var database = Path.Combine(temp.Path, "source.db");
        await File.WriteAllTextAsync(database, "not really a database", Ct);
        var size = new FileInfo(database).Length;

        Task Write(long maxBytes, int maxManifestBytes) => BackupArchive.WriteAsync(new MemoryStream(), Passphrase, database, [],
            new BackupManifest { Created = DateTime.UtcNow, HomePortVersion = "test" }, Ct, BackupCrypto.MinIterations, maxBytes, maxManifestBytes);

        var manifest = await Assert.ThrowsAsync<BackupArchiveException>(() => Write(BackupArchive.MaxExtractedBytes, maxManifestBytes: 64));
        Assert.Contains("too many for a restore", manifest.Message, StringComparison.Ordinal);

        // The files alone fit, but the reader counts the manifest too.
        var budget = await Assert.ThrowsAsync<BackupArchiveException>(() => Write(maxBytes: size + 1, BackupArchive.MaxManifestBytes));
        Assert.Contains("unpacks at most", budget.Message, StringComparison.Ordinal);
    }

    private static string Fresh(TempDirectory temp) => Directory.CreateDirectory(Path.Combine(temp.Path, Guid.NewGuid().ToString("N"))).FullName;

    private static async Task<byte[]> WriteAsync(TempDirectory temp, params (string Entry, byte[] Content)[] files)
    {
        var database = Path.Combine(temp.Path, "source.db");
        await File.WriteAllTextAsync(database, "not really a database", Ct);
        var sources = new List<(string, string)>();
        foreach (var (entry, content) in files)
        {
            var source = Path.Combine(temp.Path, Guid.NewGuid().ToString("N"));
            await File.WriteAllBytesAsync(source, content, Ct);
            sources.Add((entry, source));
        }

        using var output = new MemoryStream();
        await BackupArchive.WriteAsync(output, Passphrase, database, sources, new BackupManifest { Created = DateTime.UtcNow, HomePortVersion = "test" }, Ct,
            BackupCrypto.MinIterations);
        return output.ToArray();
    }

    /// <summary>An archive written by hand, so it can break the rules; the manifest lists <paramref name="listed"/> (default: every file).</summary>
    private static byte[] Craft((string Name, byte[] Content)[] files, Action<TarWriter>? after = null, string[]? listed = null, BackupManifestFile[]? manifestFiles = null, bool includesKeyRing = false)
    {
        using var output = new MemoryStream();
        using (var encrypted = BackupCrypto.Encrypt(output, Passphrase, BackupCrypto.MinIterations))
        using (var gzip = new GZipStream(encrypted, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                Add(tar, name, content);
            }

            var manifest = new BackupManifest
            {
                Created = DateTime.UtcNow,
                IncludesKeyRing = includesKeyRing,
                Files = manifestFiles is not null
                    ? [.. manifestFiles]
                    : [.. files.Where(f => listed is null || listed.Contains(f.Name)).Select(f => new BackupManifestFile(f.Name, f.Content.Length))],
            };
            Add(tar, BackupArchive.ManifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
            after?.Invoke(tar);
        }

        return output.ToArray();
    }

    private static void Add(TarWriter tar, string name, byte[] content) =>
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(content) });
}
