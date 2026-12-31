using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HomePort.Web.Backups;

/// <summary>
/// The encryption of an export archive (docs/backup.md, "File format"). A 57-byte header, then the payload in chunks of
/// AES-256-GCM:
/// <code>
/// "HPBACKUP" | version 1 | kdf 1 (PBKDF2-HMAC-SHA256) | iterations (uint32) | salt (16) | nonce prefix (7) | chunk size (uint32) | passphrase check (16)
/// </code>
/// The passphrase and salt give a 32-byte key with PBKDF2; HKDF splits that into the AES key and the passphrase check,
/// so a wrong passphrase is told apart from a changed file. Chunk <c>i</c> uses the nonce
/// <c>prefix | i (uint32) | 1 for the last chunk, else 0</c> and the whole header as associated data, so the header
/// can't be changed and chunks can't be reordered, dropped or cut off without a tag failing.
/// </summary>
internal static class BackupCrypto
{
    public const int HeaderSize = 57;
    public const int TagSize = 16;
    public const int DefaultIterations = 600_000;
    public const int MinIterations = 100_000;

    // An archive names its own iteration count, so a made-up file could otherwise ask for hours of work.
    public const int MaxIterations = 10_000_000;
    public const int ChunkSize = 1024 * 1024;

    private const byte FormatVersion = 1;
    private const byte KdfPbkdf2Sha256 = 1;
    private const int SaltSize = 16;
    private const int NoncePrefixSize = 7;
    private const int CheckSize = 16;
    private const int MinChunkSize = 4096;
    private const int MaxChunkSize = 4 * 1024 * 1024;
    private static readonly byte[] Magic = "HPBACKUP"u8.ToArray();
    private static readonly byte[] KeyInfo = "HomePort backup v1 aes-256-gcm"u8.ToArray();
    private static readonly byte[] CheckInfo = "HomePort backup v1 passphrase check"u8.ToArray();

    /// <summary>Encrypts everything written to the returned stream into <paramref name="output"/>; dispose it to write the last chunk.</summary>
    public static Stream Encrypt(Stream output, string passphrase, int iterations = DefaultIterations)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        header[8] = FormatVersion;
        header[9] = KdfPbkdf2Sha256;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(10), (uint)iterations);
        RandomNumberGenerator.Fill(header.AsSpan(14, SaltSize));
        RandomNumberGenerator.Fill(header.AsSpan(30, NoncePrefixSize));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(37), ChunkSize);
        var (key, check) = DeriveKeys(Normalized(passphrase), header.AsSpan(14, SaltSize), iterations);
        check.CopyTo(header, 41);
        output.Write(header);
        return new EncryptingStream(output, header, key, ChunkSize);
    }

    /// <summary>
    /// Reads the header and checks the passphrase; the returned stream gives the payload and throws
    /// <see cref="BackupArchiveException"/> as soon as a chunk was changed, and at the end when the file was cut short.
    /// </summary>
    public static Stream Decrypt(Stream input, string passphrase)
    {
        var header = new byte[HeaderSize];
        if (input.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new BackupArchiveException("This isn't a HomePort backup archive.");
        }

        if (header[8] != FormatVersion || header[9] != KdfPbkdf2Sha256)
        {
            throw new BackupArchiveException("This archive was made by a newer HomePort. Update HomePort first.");
        }

        var iterations = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(10));
        var chunkSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(37));
        if (iterations is < MinIterations or > MaxIterations || chunkSize is < MinChunkSize or > MaxChunkSize)
        {
            throw new BackupArchiveException("The archive is damaged or was changed.");
        }

        var normalized = Normalized(passphrase);
        var (key, check) = DeriveKeys(normalized, header.AsSpan(14, SaltSize), (int)iterations);
        // An archive from before HomePort had ICU has the passphrase as it was typed.
        if (!CryptographicOperations.FixedTimeEquals(check, header.AsSpan(41, CheckSize)) && normalized != passphrase)
        {
            CryptographicOperations.ZeroMemory(key);
            (key, check) = DeriveKeys(passphrase, header.AsSpan(14, SaltSize), (int)iterations);
        }

        if (!CryptographicOperations.FixedTimeEquals(check, header.AsSpan(41, CheckSize)))
        {
            CryptographicOperations.ZeroMemory(key);
            throw new BackupArchiveException("Wrong passphrase, or the archive was changed.", wrongPassphrase: true);
        }

        return new DecryptingStream(input, header, key, (int)chunkSize);
    }

    private static string Normalized(string passphrase)
    {
        try
        {
            return passphrase.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Not valid Unicode (a lone surrogate): as it was typed.
            return passphrase;
        }
    }

    private static (byte[] Key, byte[] Check) DeriveKeys(string passphrase, ReadOnlySpan<byte> salt, int iterations)
    {
        var password = Encoding.UTF8.GetBytes(passphrase);
        var secret = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            return (HKDF.Expand(HashAlgorithmName.SHA256, secret, 32, KeyInfo), HKDF.Expand(HashAlgorithmName.SHA256, secret, CheckSize, CheckInfo));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static void Nonce(Span<byte> nonce, ReadOnlySpan<byte> header, uint index, bool last)
    {
        header.Slice(30, NoncePrefixSize).CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce[NoncePrefixSize..], index);
        nonce[11] = last ? (byte)1 : (byte)0;
    }

    private sealed class EncryptingStream(Stream output, byte[] header, byte[] key, int chunkSize) : Stream
    {
        private readonly AesGcm _aes = new(key, TagSize);
        private readonly byte[] _plain = new byte[chunkSize];
        private readonly byte[] _sealed = new byte[chunkSize + TagSize];
        private int _filled;
        private uint _index;
        private bool _finished;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => !_finished;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_finished, this);
            while (buffer.Length > 0)
            {
                // A full chunk is only written once more data follows, so the last chunk is always the one marked last.
                if (_filled == _plain.Length)
                {
                    Seal(last: false);
                }

                var take = Math.Min(buffer.Length, _plain.Length - _filled);
                buffer[..take].CopyTo(_plain.AsSpan(_filled));
                _filled += take;
                buffer = buffer[take..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_finished)
            {
                _finished = true;
                try
                {
                    Seal(last: true);
                    output.Flush();
                }
                finally
                {
                    _aes.Dispose();
                    CryptographicOperations.ZeroMemory(_plain);
                    CryptographicOperations.ZeroMemory(key);
                }
            }

            base.Dispose(disposing);
        }

        private void Seal(bool last)
        {
            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, header, _index, last);
            _aes.Encrypt(nonce, _plain.AsSpan(0, _filled), _sealed.AsSpan(0, _filled), _sealed.AsSpan(_filled, TagSize), header);
            output.Write(_sealed, 0, _filled + TagSize);
            _index = checked(_index + 1);
            _filled = 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class DecryptingStream(Stream input, byte[] header, byte[] key, int chunkSize) : Stream
    {
        private readonly AesGcm _aes = new(key, TagSize);

        // One chunk and its tag, plus one byte read ahead to know whether this chunk is the last.
        private readonly byte[] _sealed = new byte[chunkSize + TagSize + 1];
        private readonly byte[] _plain = new byte[chunkSize];
        private int _sealedFilled;
        private int _plainStart;
        private int _plainEnd;
        private uint _index;
        private bool _ended;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            while (_plainStart == _plainEnd)
            {
                if (_ended)
                {
                    return 0;
                }

                Open();
            }

            var take = Math.Min(buffer.Length, _plainEnd - _plainStart);
            _plain.AsSpan(_plainStart, take).CopyTo(buffer);
            _plainStart += take;
            return take;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        private void Open()
        {
            var want = chunkSize + TagSize + 1;
            _sealedFilled += input.ReadAtLeast(_sealed.AsSpan(_sealedFilled, want - _sealedFilled), want - _sealedFilled, throwOnEndOfStream: false);
            var last = _sealedFilled < want;
            var length = last ? _sealedFilled : chunkSize + TagSize;
            if (length < TagSize)
            {
                throw new BackupArchiveException("The archive is incomplete: it was cut short.");
            }

            Span<byte> nonce = stackalloc byte[12];
            Nonce(nonce, header, _index, last);
            var plainLength = length - TagSize;
            try
            {
                _aes.Decrypt(nonce, _sealed.AsSpan(0, plainLength), _sealed.AsSpan(plainLength, TagSize), _plain.AsSpan(0, plainLength), header);
            }
            catch (AuthenticationTagMismatchException)
            {
                throw new BackupArchiveException("The archive is damaged, incomplete or was changed.");
            }

            _plainStart = 0;
            _plainEnd = plainLength;
            _index = checked(_index + 1);
            if (last)
            {
                _ended = true;
                _sealedFilled = 0;
            }
            else
            {
                // The byte read ahead starts the next chunk.
                _sealed[0] = _sealed[want - 1];
                _sealedFilled = 1;
            }
        }

        public override void Flush()
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _aes.Dispose();
                CryptographicOperations.ZeroMemory(_plain);
                CryptographicOperations.ZeroMemory(key);
            }

            base.Dispose(disposing);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>An archive that can't be restored, with a message that is safe to show (never a path or a passphrase).</summary>
internal sealed class BackupArchiveException(string message, bool wrongPassphrase = false) : Exception(message)
{
    public bool WrongPassphrase { get; } = wrongPassphrase;
}
