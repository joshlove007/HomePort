using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using HomePort.Data;
using HomePort.Web.AdminApi;
using HomePort.Web.Certificates;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace HomePort.Web.Https;

/// <summary>
/// The certificate for each new https connection. The stored ones are held in memory and swapped as a whole; which one a name
/// gets is worked out per connection (<see cref="CertificateChooser"/>), so one that starts or stops being valid counts at
/// that moment. Open connections carry on with the one they have.
/// </summary>
internal sealed partial class EdgeCertificates(
    IServiceScopeFactory scopes, CertificateFiles files, EdgeNames names, HostNetworks networks, HomePortOptions options, TimeProvider time, ILogger<EdgeCertificates> logger)
{
    private volatile Loaded _loaded = new([], new Dictionary<string, ServedCertificate>(), new CertificateSettings());
    private readonly ConcurrentDictionary<string, (SslStreamCertificateContext Context, DateTime Made)> _madeUp = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, bool> _unusable = new(StringComparer.Ordinal);

    private sealed record Loaded(IReadOnlyList<ServableCertificate> Certificates, IReadOnlyDictionary<string, ServedCertificate> Open, CertificateSettings Settings);

    private static readonly CipherSuitesPolicy? Ciphers = OperatingSystem.IsLinux()
        ? new CipherSuitesPolicy(
        [
            TlsCipherSuite.TLS_AES_128_GCM_SHA256, TlsCipherSuite.TLS_AES_256_GCM_SHA384, TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
            TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256, TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
        ])
        : null;

    /// <summary>Reads the stored certificates again. False when one that should be here couldn't be opened.</summary>
    public async Task<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var settings = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<CertificateSettings>(CertificateSettings.Section, cancellationToken);
        var before = _loaded.Open;
        var open = new Dictionary<string, ServedCertificate>(StringComparer.Ordinal);
        var servable = settings.Items.Select(item => new ServableCertificate(item.Id, item.ByHand, Open(item.Current), Open(item.Previous))).ToList();
        _loaded = new Loaded(servable, open, settings);
        return settings.Items.TrueForAll(item => item.Current is null || open.ContainsKey(KeyOf(item.Current)));

        // One that's open already isn't read again, so a disk that fails for a moment doesn't take it away.
        CertificateVersion? Open(CertificateVersion? version)
        {
            if (version is null)
            {
                return null;
            }

            if ((before.GetValueOrDefault(KeyOf(version)) ?? files.Open(version)) is not { } certificate)
            {
                // It's tried again and again, but said once.
                if (_unusable.TryAdd(KeyOf(version), true))
                {
                    LogUnusable(logger, version.Fingerprint);
                }

                return null;
            }

            _unusable.TryRemove(KeyOf(version), out _);
            open[KeyOf(version)] = certificate;
            // Keeps the stored version's file and chain, by which it's found again.
            return new CertificateVersion
            {
                File = version.File, Chain = version.Chain, Names = certificate.Facts.Names, NotBefore = certificate.Facts.NotBefore, NotAfter = certificate.Facts.NotAfter,
                Fingerprint = version.Fingerprint, Trust = version.Trust, Issuer = certificate.Facts.Issuer, KeyType = certificate.Facts.KeyType,
            };
        }
    }

    /// <summary>Lets go of every key, for while https is off.</summary>
    public void Forget() => _loaded = new([], new Dictionary<string, ServedCertificate>(), new CertificateSettings());

    /// <summary>The stored certificate for <paramref name="name"/> now, valid or not; null when none covers it.</summary>
    public ServedCertificate? For(string name)
    {
        var loaded = _loaded;
        var choice = CertificateChooser.Choose(name, loaded.Certificates, loaded.Settings.Choices.GetValueOrDefault(name), loaded.Settings.DefaultId, time.GetUtcNow().UtcDateTime);
        return choice.Version is { } version ? loaded.Open.GetValueOrDefault(KeyOf(version)) : null;
    }

    /// <summary>
    /// How to answer a connection that asks for a name (or none). A name that isn't HomePort's gets nothing, not even a
    /// certificate, and only someone at home (or on this machine) gets the one for the server's own address: it has that address in it.
    /// </summary>
    public SslServerAuthenticationOptions Answer(TlsHandshakeCallbackContext handshake, HttpsSettings settings)
    {
        var edge = handshake.Connection.Features.Get<EdgeConnection>();
        var name = GateSettings.NormalizeHostName(HostNames.Ascii(handshake.ClientHelloInfo.ServerName));
        SslStreamCertificateContext context;
        if (name.Length == 0)
        {
            var peer = (handshake.Connection.RemoteEndPoint as IPEndPoint)?.Address;
            var (client, _) = networks.Client(peer, settings, options.Address.Networks);
            context = (client is not null && SetupOptions.IsLocal(client)) || (peer is not null && IPAddress.IsLoopback(HostNetworks.Plain(peer))) ? MakeUp(string.Empty, settings) : throw new AuthenticationException("No name was asked for.");
        }
        else if (!names.IsKnown(name))
        {
            throw new AuthenticationException("Not one of HomePort's names.");
        }
        else if (For(name) is { } certificate)
        {
            edge?.Certificate = certificate;
            context = certificate.Context;
        }
        else
        {
            context = MakeUp(name, settings);
        }

        return new SslServerAuthenticationOptions
        {
            ServerCertificateContext = context,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CipherSuitesPolicy = Ciphers,
            AllowRenegotiation = false,
        };
    }

    // One per name and kept, so a browser that was told to go on anyway isn't asked again and a page doesn't lose its live
    // connection. Only for known names, so there are never many.
    private SslStreamCertificateContext MakeUp(string name, HttpsSettings settings)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var key = name.Length > 0 ? name : $"[{settings.Local}]";
        if (!_madeUp.TryGetValue(key, out var made) || (now - made.Made).Duration().TotalDays > ServedCertificate.MadeUpDays / 2)
        {
            made = _madeUp[key] = (ServedCertificate.MakeUp(name.Length > 0 ? name : null, name.Length > 0 ? null : settings.Local, now), now);
        }

        return made.Context;
    }

    private static string KeyOf(CertificateVersion version) => $"{version.File}/{version.Fingerprint}/{version.Chain}";

    [LoggerMessage(EventId = 2620, Level = LogLevel.Warning, Message = "The certificate with fingerprint {Fingerprint} can't be used for https: its files are missing or damaged")]
    private static partial void LogUnusable(ILogger logger, string fingerprint);
}

/// <summary>
/// The names HomePort answers to on its outside ports: its own and the enabled apps', and one HomePort is checking right now
/// (<see cref="WildcardProbe"/>). Stricter than <see cref="UnknownHosts.IsKnown"/>: not loopback, and never "any name".
/// </summary>
internal sealed class EdgeNames(UnknownHosts hosts, GateConfig gate, WildcardProbes probes)
{
    /// <param name="name">Normalized (<see cref="GateSettings.NormalizeHostName"/>, in ASCII).</param>
    public bool IsKnown(string name) => IsServed(name) || probes.IsUnderWay(name);

    /// <summary>HomePort's own name or an app's.</summary>
    public bool IsServed(string name) => name.Length > 0 && (hosts.IsOwnName(name) || gate.Match(new HostString(name)) is not null);
}
