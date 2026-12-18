using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using HomePort.Web.Auth;

namespace HomePort.Tests;

/// <summary>
/// Real TLS against a throwaway OpenLDAP container whose certificate comes from a CA made up for the run. Opt-in
/// (<c>HOMEPORT_LDAP_TLS=1</c>, needs Docker), like the parity tests; otherwise skipped. On Windows it exercises the
/// managed certificate check, on Linux OpenLDAP's own check against the uploaded CA's trust folder. The server's
/// certificate names only one host, so connecting by its IP address must fail the host name check.
/// </summary>
public sealed class LdapTlsTests(OpenLdapContainer server) : IClassFixture<OpenLdapContainer>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [LdapTlsFact]
    public async Task Ldaps_and_starttls_bind_when_the_directory_certificate_chains_to_the_uploaded_ca()
    {
        using var data = new TempDirectory();
        var gateway = await GatewayTrustingAsync(data, server.Ca);

        AssertBound(await BindAsync(gateway, Ldaps(server.Host)));
        AssertBound(await BindAsync(gateway, StartTls(server.Host)));
        Assert.Equal(LdapBindStatus.InvalidCredentials, (await BindAsync(gateway, Ldaps(server.Host), "wrong")).Status);
    }

    [LdapTlsFact]
    public async Task Without_the_ca_or_with_another_one_the_certificate_is_refused()
    {
        using var data = new TempDirectory();
        using var otherCa = TestCertificates.CreateCa("CN=Somebody Else's CA");
        var untrusting = new LdapGateway(new LdapCertificateAuthority(Path.Combine(data.Path, "none")));
        var otherTrusting = await GatewayTrustingAsync(data, otherCa);

        Assert.NotEqual(LdapBindStatus.Ok, (await BindAsync(untrusting, Ldaps(server.Host))).Status);
        Assert.NotEqual(LdapBindStatus.Ok, (await BindAsync(untrusting, StartTls(server.Host))).Status);
        Assert.NotEqual(LdapBindStatus.Ok, (await BindAsync(otherTrusting, Ldaps(server.Host))).Status);
        Assert.NotEqual(LdapBindStatus.Ok, (await BindAsync(otherTrusting, StartTls(server.Host))).Status);
    }

    [LdapTlsFact]
    public async Task The_host_name_must_match_the_certificate_even_with_the_right_ca()
    {
        using var data = new TempDirectory();
        var gateway = await GatewayTrustingAsync(data, server.Ca);

        Assert.NotEqual(LdapBindStatus.Ok, (await BindAsync(gateway, Ldaps(server.OtherAddress))).Status);
        Assert.NotEqual(LdapBindStatus.Ok, (await BindAsync(gateway, StartTls(server.OtherAddress))).Status);
    }

    [LdapTlsFact]
    public async Task With_several_servers_each_certificate_is_checked_against_the_server_it_came_from()
    {
        using var data = new TempDirectory();
        var gateway = await GatewayTrustingAsync(data, server.Ca);
        // Both entries reach the same server, whose certificate names only the second. The first must refuse it even
        // though that name is configured too, and the sign-in then succeeds through the second.
        var ldaps = new LdapSettings { Enabled = true, Hosts = [$"ldaps://{server.OtherAddress}:{server.LdapsPort}", $"ldaps://{server.Host}"], BaseDn = OpenLdapContainer.BaseDn };
        var startTls = new LdapSettings { Enabled = true, Hosts = [$"ldap://{server.OtherAddress}:{server.LdapPort}", $"ldap://{server.Host}"], UseStartTls = true, BaseDn = OpenLdapContainer.BaseDn };
        var onlyTheWrongName = new LdapSettings { Enabled = true, Hosts = [$"ldaps://{server.OtherAddress}:{server.LdapsPort}"], BaseDn = OpenLdapContainer.BaseDn };

        var overLdaps = await BindAsync(gateway, ldaps);
        var overStartTls = await BindAsync(gateway, startTls);
        var refused = await BindAsync(gateway, onlyTheWrongName);

        AssertBound(overLdaps);
        AssertBound(overStartTls);
        Assert.Equal(server.Host, overLdaps.Server);
        Assert.Equal(server.Host, overStartTls.Server);
        Assert.NotEqual(LdapBindStatus.Ok, refused.Status);
        Assert.Equal(server.OtherAddress, refused.Server);
    }

    [LdapTlsFact]
    public async Task Turning_the_check_off_only_works_on_windows()
    {
        using var data = new TempDirectory();
        var untrusting = new LdapGateway(new LdapCertificateAuthority(Path.Combine(data.Path, "none")));
        var settings = Ldaps(server.Host);
        settings.VerifyCertificate = false;

        var result = await BindAsync(untrusting, settings);

        Assert.Equal(LdapGateway.CanSkipCertificateCheck, result.Status == LdapBindStatus.Ok);
    }

    private static void AssertBound(LdapBindResult result) =>
        Assert.True(result.Status == LdapBindStatus.Ok, $"{result.Status}: {result.Error}");

    private static async Task<LdapGateway> GatewayTrustingAsync(TempDirectory data, X509Certificate2 ca)
    {
        var authority = new LdapCertificateAuthority(Path.Combine(data.Path, Guid.NewGuid().ToString("N")));
        Assert.Equal((true, null), await authority.SaveAsync(ca.RawData, Cancel));
        return new LdapGateway(authority);
    }

    private static Task<LdapBindResult> BindAsync(LdapGateway gateway, LdapSettings settings, string password = OpenLdapContainer.Password) =>
        gateway.BindAsync(settings, OpenLdapContainer.BindDn, password, null, Cancel);

    private LdapSettings Ldaps(string host) =>
        new() { Enabled = true, Hosts = [$"ldaps://{host}:{server.LdapsPort}"], BaseDn = OpenLdapContainer.BaseDn };

    private LdapSettings StartTls(string host) =>
        new() { Enabled = true, Hosts = [$"ldap://{host}:{server.LdapPort}"], UseStartTls = true, BaseDn = OpenLdapContainer.BaseDn };
}

/// <summary>The same against a directory that refuses anonymous binds, which StartTLS on Linux must cope with.</summary>
public sealed class LdapTlsWithoutAnonymousBindsTests(OpenLdapContainerWithoutAnonymousBinds server) : IClassFixture<OpenLdapContainerWithoutAnonymousBinds>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [LdapTlsFact]
    public async Task Starttls_and_ldaps_still_bind_when_anonymous_binds_are_refused()
    {
        using var data = new TempDirectory();
        var authority = new LdapCertificateAuthority(Path.Combine(data.Path, "certs"));
        Assert.Equal((true, null), await authority.SaveAsync(server.Ca.RawData, Cancel));
        var gateway = new LdapGateway(authority);
        var plain = new LdapSettings { Enabled = true, Hosts = [$"ldap://{server.Host}:{server.LdapPort}"], BaseDn = OpenLdapContainer.BaseDn };
        var startTls = new LdapSettings { Enabled = true, Hosts = [$"ldap://{server.Host}:{server.LdapPort}"], UseStartTls = true, BaseDn = OpenLdapContainer.BaseDn };
        var ldaps = new LdapSettings { Enabled = true, Hosts = [$"ldaps://{server.Host}:{server.LdapsPort}"], BaseDn = OpenLdapContainer.BaseDn };

        var anonymous = await gateway.BindAsync(plain, string.Empty, string.Empty, null, Cancel);
        var overStartTls = await gateway.BindAsync(startTls, OpenLdapContainer.BindDn, OpenLdapContainer.Password, null, Cancel);
        var overLdaps = await gateway.BindAsync(ldaps, OpenLdapContainer.BindDn, OpenLdapContainer.Password, null, Cancel);

        Assert.NotEqual(LdapBindStatus.Ok, anonymous.Status);
        Assert.True(overStartTls.Status == LdapBindStatus.Ok, $"{overStartTls.Status}: {overStartTls.Error}");
        Assert.True(overLdaps.Status == LdapBindStatus.Ok, $"{overLdaps.Status}: {overLdaps.Error}");
    }
}

/// <summary>Runs only with <c>HOMEPORT_LDAP_TLS=1</c>: it needs Docker and starts an OpenLDAP container.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LdapTlsFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "HOMEPORT_LDAP_TLS";

    public LdapTlsFactAttribute(
        [System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!IsEnabled)
        {
            Skip = $"LDAP TLS tests need Docker; set {EnvironmentVariable}=1 to run them.";
        }
    }

    public static bool IsEnabled => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";
}

/// <summary>
/// An Alpine OpenLDAP server (<c>slapd</c>) with LDAPS and StartTLS, its certificate issued by <see cref="Ca"/> for
/// <see cref="Host"/> only; <see cref="OtherAddress"/> reaches the same server under a name the certificate doesn't
/// have. Bind as <see cref="BindDn"/>. By default its ports are published on 127.0.0.1 and <see cref="Host"/> is
/// <c>localhost</c>. When the tests themselves run in a container, set <c>HOMEPORT_LDAP_TLS_NETWORK</c> to a Docker
/// network both containers are on: the server is then reached by its container name on that network.
/// </summary>
public class OpenLdapContainer : IAsyncLifetime
{
    public const string BaseDn = "dc=corp,dc=test";
    public const string BindDn = "cn=probe,dc=corp,dc=test";
    public const string Password = "Probe-pass-1";
    public const string NetworkVariable = "HOMEPORT_LDAP_TLS_NETWORK";

    private const string Image = "homeport-ldap-tls-test:2";

    private const string Dockerfile = """
        FROM alpine:3.22
        RUN apk add --no-cache openldap openldap-back-mdb && mkdir -p /data /certs /run/openldap \
         && printf '%s\n' \
              'include /etc/openldap/schema/core.schema' \
              'pidfile /run/openldap/slapd.pid' \
              'modulepath /usr/lib/openldap' \
              'moduleload back_mdb.so' \
              'TLSCertificateFile /certs/server.pem' \
              'TLSCertificateKeyFile /certs/server.key' \
              'database mdb' \
              'suffix "dc=corp,dc=test"' \
              'rootdn "cn=probe,dc=corp,dc=test"' \
              'rootpw Probe-pass-1' \
              'directory /data' > /etc/openldap/slapd.conf
        ENTRYPOINT ["sh", "-c", "printf '%s' \"$LDAP_CERT\" > /certs/server.pem && printf '%s' \"$LDAP_KEY\" > /certs/server.key && if [ -n \"$LDAP_DISALLOW_ANONYMOUS\" ]; then sed -i '1i disallow bind_anon' /etc/openldap/slapd.conf; fi && exec slapd -d 0 -f /etc/openldap/slapd.conf -h 'ldap:/// ldaps:///'"]
        """;

    private readonly string _name = "homeport-ldap-tls-" + Guid.NewGuid().ToString("N")[..12];
    private readonly string? _network = Environment.GetEnvironmentVariable(NetworkVariable) is { Length: > 0 } network ? network : null;

    public X509Certificate2 Ca { get; } = TestCertificates.CreateCa("CN=HomePort LDAP Test CA, O=HomePort");

    /// <summary>Runs slapd with <c>disallow bind_anon</c>, as many directories are set up.</summary>
    protected virtual bool DisallowAnonymousBinds => false;

    /// <summary>The name in the server's certificate.</summary>
    public string Host => _network is null ? "localhost" : _name;

    /// <summary>An IPv4 address of the same server, not in its certificate.</summary>
    public string OtherAddress { get; private set; } = "127.0.0.1";

    public int LdapPort { get; private set; } = 389;

    public int LdapsPort { get; private set; } = 636;

    public async ValueTask InitializeAsync()
    {
        if (!LdapTlsFactAttribute.IsEnabled)
        {
            return;
        }

        var (certificate, key) = TestCertificates.CreateServerWithKey(Ca, Host);
        using (certificate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await DockerAsync(["build", "-t", Image, "-"], timeout.Token, Dockerfile);
            string[] placement = _network is null ? ["-p", "127.0.0.1::389", "-p", "127.0.0.1::636"] : ["--network", _network];
            await DockerAsync(
                ["run", "-d", "--rm", "--name", _name, "--label", "homeport.ldaptls=1", .. placement, "-e", "LDAP_CERT", "-e", "LDAP_KEY", "-e", "LDAP_DISALLOW_ANONYMOUS", Image],
                timeout.Token,
                environment: new() { ["LDAP_CERT"] = certificate.ExportCertificatePem() + "\n", ["LDAP_KEY"] = key, ["LDAP_DISALLOW_ANONYMOUS"] = DisallowAnonymousBinds ? "1" : string.Empty });
            if (_network is null)
            {
                LdapPort = await PortAsync(389, timeout.Token);
                LdapsPort = await PortAsync(636, timeout.Token);
            }
            else
            {
                OtherAddress = await DockerAsync(["inspect", "-f", "{{range .NetworkSettings.Networks}}{{.IPAddress}} {{end}}", _name], timeout.Token);
                OtherAddress = OtherAddress.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            }

            await WaitForAsync(timeout.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Ca.Dispose();
        if (LdapTlsFactAttribute.IsEnabled)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try
            {
                await DockerAsync(["rm", "-f", _name], timeout.Token);
            }
            catch (InvalidOperationException)
            {
                // Already gone (--rm).
            }
        }
    }

    // The mapping can take a moment to show up after `docker run` returns.
    private async Task<int> PortAsync(int containerPort, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var mapping = await DockerAsync(["port", _name, $"{containerPort}/tcp"], cancellationToken);
            if (mapping.Length > 0)
            {
                return int.Parse(mapping.Split('\n')[0].Trim().Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
            }

            if (attempt == 20)
            {
                throw new InvalidOperationException($"The OpenLDAP container publishes no port {containerPort}: {await LogsAsync(cancellationToken)}");
            }

            await Task.Delay(250, cancellationToken);
        }
    }

    // slapd needs a moment after the container starts: wait for an actual (plain) LDAP answer.
    private async Task WaitForAsync(CancellationToken cancellationToken)
    {
        var plain = new LdapGateway();
        var settings = new LdapSettings { Enabled = true, Hosts = [$"ldap://{Host}:{LdapPort}"], BaseDn = BaseDn };
        for (var attempt = 0; ; attempt++)
        {
            if ((await plain.BindAsync(settings, BindDn, Password, null, cancellationToken)).Status == LdapBindStatus.Ok)
            {
                return;
            }

            if (attempt == 120)
            {
                throw new InvalidOperationException($"The OpenLDAP container at {Host}:{LdapPort} never answered: {await LogsAsync(cancellationToken)}");
            }

            await Task.Delay(250, cancellationToken);
        }
    }

    private async Task<string> LogsAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await DockerAsync(["logs", _name], cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    private static async Task<string> DockerAsync(
        IReadOnlyList<string> args, CancellationToken cancellationToken, string? input = null, Dictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in environment ?? [])
        {
            start.Environment[key] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the docker CLI.");
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {args[0]} failed ({process.ExitCode}): {(await error).Trim()}");
        }

        return (await output).Trim();
    }
}

/// <summary><see cref="OpenLdapContainer"/> with <c>disallow bind_anon</c>.</summary>
public sealed class OpenLdapContainerWithoutAnonymousBinds : OpenLdapContainer
{
    protected override bool DisallowAnonymousBinds => true;
}
