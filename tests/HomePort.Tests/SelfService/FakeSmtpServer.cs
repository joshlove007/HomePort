using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HomePort.Tests.SelfService;

/// <summary>An email the fake server accepted.</summary>
internal sealed record ReceivedMail(string From, string To, string Subject, string Body, string Raw);

/// <summary>
/// A tiny SMTP server on a loopback port for tests: greets, answers EHLO (optionally offering STARTTLS, or speaking TLS
/// from the start), takes AUTH PLAIN or LOGIN, and keeps every message it receives. Synthetic data only.
/// </summary>
internal sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _hung;

    // Completed (and replaced) whenever a message arrives.
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeSmtpServer(X509Certificate2? certificate = null, bool implicitTls = false)
    {
        Certificate = certificate;
        ImplicitTls = implicitTls;
        _listener.Start();
        _loop = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public X509Certificate2? Certificate { get; }

    public bool ImplicitTls { get; }

    /// <summary>When set, AUTH must carry exactly these.</summary>
    public (string User, string Password)? Credentials { get; set; }

    /// <summary>Never answer QUIT (and keep the connection open), as a stuck server would after taking the message.</summary>
    public bool SilentQuit { get; set; }

    /// <summary>While set, new connections get no answer until it completes, as from a server that hangs.</summary>
    public Task? Hang { get; set; }

    /// <summary>How many connections have waited for <see cref="Hang"/>.</summary>
    public int Hung => Volatile.Read(ref _hung);

    /// <summary>Only offer AUTH LOGIN (as some providers do).</summary>
    public bool LoginOnly { get; set; }

    /// <summary>Recipients the server refuses (550) at RCPT TO.</summary>
    public Func<string, bool>? RefuseRecipient { get; set; }

    public ConcurrentQueue<ReceivedMail> Messages { get; } = new();

    /// <summary>Every AUTH that arrived, decoded.</summary>
    public ConcurrentQueue<(string User, string Password)> SignIns { get; } = new();

    /// <summary>
    /// Waits until a message matching <paramref name="match"/> arrived; it returns as soon as one does. The limit only
    /// turns a mail that never comes into a failure instead of a hang, so it is far beyond what a busy machine needs.
    /// </summary>
    public async Task<ReceivedMail> WaitForAsync(Func<ReceivedMail, bool> match, TimeSpan? timeout = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(timeout ?? TimeSpan.FromMinutes(2));
        while (true)
        {
            // Taken before looking, so a message that arrives in between still wakes this up.
            var arrived = Volatile.Read(ref _arrived).Task;
            if (Messages.FirstOrDefault(match) is { } found)
            {
                return found;
            }

            try
            {
                await arrived.WaitAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("No matching email arrived.");
            }
        }
    }

    private void Received(ReceivedMail mail)
    {
        Messages.Enqueue(mail);
        Interlocked.Exchange(ref _arrived, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    /// <summary>A certificate authority and a server certificate it signed for 127.0.0.1 and localhost, made up for the test.</summary>
    public static (X509Certificate2 Authority, X509Certificate2 Server) MakeCertificates()
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=HomePort Test Mail CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var now = DateTimeOffset.UtcNow;
        using var authority = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));

        using var serverKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var signed = request.Create(authority, now.AddDays(-1), now.AddDays(29), [1, 2, 3, 4]);
        using var withKey = signed.CopyWithPrivateKey(serverKey);
        // Windows' TLS stack wants a key it can use from a store; a PFX round trip gives it one.
        var server = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
        return (X509CertificateLoader.LoadCertificate(authority.RawData), server);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                if (Hang is { } hang)
                {
                    Interlocked.Increment(ref _hung);
                    await hang.WaitAsync(_stop.Token);
                }

                Stream stream = client.GetStream();
                if (ImplicitTls)
                {
                    stream = await StartTlsAsync(stream);
                }

                var session = new Session(stream);
                await session.WriteAsync("220 fake.example.test ESMTP");
                await ConverseAsync(session);
            }
            catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }

    private async Task<Stream> StartTlsAsync(Stream stream)
    {
        var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(Certificate!);
        return tls;
    }

    private async Task ConverseAsync(Session session)
    {
        string? from = null;
        string? to = null;
        while (await session.ReadLineAsync() is { } line)
        {
            var verb = line.Split(' ')[0].ToUpperInvariant();
            switch (verb)
            {
                case "EHLO":
                    var offers = new List<string> { "fake.example.test", LoginOnly ? "AUTH LOGIN" : "AUTH PLAIN LOGIN" };
                    if (Certificate is not null && !ImplicitTls && session.Stream is not SslStream)
                    {
                        offers.Add("STARTTLS");
                    }

                    for (var i = 0; i < offers.Count; i++)
                    {
                        await session.WriteAsync($"250{(i == offers.Count - 1 ? ' ' : '-')}{offers[i]}");
                    }

                    break;
                case "STARTTLS":
                    await session.WriteAsync("220 go ahead");
                    session = new Session(await StartTlsAsync(session.Stream));
                    break;
                case "AUTH" when line.StartsWith("AUTH PLAIN ", StringComparison.OrdinalIgnoreCase):
                    var parts = Encoding.UTF8.GetString(Convert.FromBase64String(line[11..])).Split('\0');
                    await AcceptSignInAsync(session, parts[1], parts[2]);
                    break;
                case "AUTH":
                    await session.WriteAsync("334 VXNlcm5hbWU6");
                    var user = Encoding.UTF8.GetString(Convert.FromBase64String(await session.ReadLineAsync() ?? string.Empty));
                    await session.WriteAsync("334 UGFzc3dvcmQ6");
                    var password = Encoding.UTF8.GetString(Convert.FromBase64String(await session.ReadLineAsync() ?? string.Empty));
                    await AcceptSignInAsync(session, user, password);
                    break;
                case "MAIL":
                    from = Between(line);
                    await session.WriteAsync("250 OK");
                    break;
                case "RCPT":
                    to = Between(line);
                    await session.WriteAsync(RefuseRecipient?.Invoke(to) == true ? "550 mailbox unavailable" : "250 OK");
                    break;
                case "DATA":
                    await session.WriteAsync("354 go on");
                    var raw = new StringBuilder();
                    while (await session.ReadLineAsync() is { } data && data != ".")
                    {
                        raw.Append(data).Append("\r\n");
                    }

                    Received(Parse(from!, to!, raw.ToString()));
                    await session.WriteAsync("250 queued");
                    break;
                case "QUIT" when SilentQuit:
                    await Task.Delay(Timeout.Infinite, _stop.Token);
                    return;
                case "QUIT":
                    await session.WriteAsync("221 bye");
                    return;
                default:
                    await session.WriteAsync("502 not here");
                    break;
            }
        }
    }

    private async Task AcceptSignInAsync(Session session, string user, string password)
    {
        SignIns.Enqueue((user, password));
        await session.WriteAsync(Credentials is not { } expected || (expected.User == user && expected.Password == password) ? "235 welcome" : "535 no");
    }

    private static string Between(string line) => line[(line.IndexOf('<', StringComparison.Ordinal) + 1)..line.LastIndexOf('>')];

    private static ReceivedMail Parse(string from, string to, string raw)
    {
        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headers = raw[..split];
        var subjectLine = headers.Split("\r\n").First(h => h.StartsWith("Subject: ", StringComparison.Ordinal))[9..];
        var subject = subjectLine.StartsWith("=?utf-8?B?", StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(subjectLine[10..^2]))
            : subjectLine;
        var body = Encoding.UTF8.GetString(Convert.FromBase64String(raw[(split + 4)..].Replace("\r\n", string.Empty, StringComparison.Ordinal)));
        return new ReceivedMail(from, to, subject, body, raw);
    }

    // The reader only wraps the connection, which ServeAsync disposes.
#pragma warning disable CA1001
    private sealed class Session(Stream stream)
    {
        private readonly StreamReader _reader = new(stream, Encoding.ASCII, false, 1024, leaveOpen: true);

        public Stream Stream { get; } = stream;

        public Task<string?> ReadLineAsync() => _reader.ReadLineAsync();

        public async Task WriteAsync(string line)
        {
            await Stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"));
            await Stream.FlushAsync();
        }
    }
#pragma warning restore CA1001
}
