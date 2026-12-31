namespace HomePort.Web.Certificates;

/// <summary>
/// Reads uploads for the page, one at a time for the whole of HomePort: opening a passphrase is slow on purpose, and
/// leaving the page doesn't stop it. A second one meanwhile is told to try again instead of waiting in line.
/// </summary>
internal sealed class CertificateUploads : IDisposable
{
    public const string Busy = "HomePort is still reading another certificate. Try again in a few seconds.";

    private readonly SemaphoreSlim _one = new(1);

    /// <summary>What reads one; tests put in one they can hold.</summary>
    internal Func<byte[], byte[]?, string?, DateTime, (ReadCertificate? Certificate, string? Problem)> Reader { get; init; } = CertificateReader.Read;

    /// <summary><see cref="CertificateReader.Read"/>, off the caller's thread. The caller wipes the files afterwards.</summary>
    public async Task<(ReadCertificate? Certificate, string? Problem)> ReadAsync(byte[] certificateFile, byte[]? keyFile, string? passphrase, DateTime now)
    {
        if (!await _one.WaitAsync(0))
        {
            return (null, Busy);
        }

        try
        {
            return await Task.Run(() => Reader(certificateFile, keyFile, passphrase, now));
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose() => _one.Dispose();
}
