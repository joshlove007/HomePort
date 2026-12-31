using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>
/// The configuration <see cref="ForwardAuthSnippet"/> writes, in real proxies in front of a real HomePort: who gets in,
/// where guests are sent, and that a browser can't say who it is. Needs Docker on Linux (<c>HOMEPORT_PROXY_SNIPPETS=1</c>,
/// set in CI): the proxies share the host's network, so nothing listens outside loopback.
/// </summary>
public sealed class ForwardAuthProxyTests
{
    private const string Host = "sonarr.example.com";
    private const string Password = "correct horse battery";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static bool Enabled => OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("HOMEPORT_PROXY_SNIPPETS") == "1";

    [Theory(Skip = "Needs Docker on Linux; set HOMEPORT_PROXY_SNIPPETS=1 to run it.", SkipUnless = nameof(Enabled))]
    [InlineData(ForwardAuthProxy.Nginx, false)]
    [InlineData(ForwardAuthProxy.Nginx, true)]
    [InlineData(ForwardAuthProxy.NginxProxyManager, false)]
    [InlineData(ForwardAuthProxy.Traefik, false)]
    [InlineData(ForwardAuthProxy.Traefik, true)]
    [InlineData(ForwardAuthProxy.Caddy, false)]
    [InlineData(ForwardAuthProxy.Caddy, true)]
    [InlineData(ForwardAuthProxy.Nginx, true, "/books")]
    [InlineData(ForwardAuthProxy.NginxProxyManager, true, "/books")]
    [InlineData(ForwardAuthProxy.Traefik, true, "/books")]
    [InlineData(ForwardAuthProxy.Caddy, true, "/books")]
    [InlineData(ForwardAuthProxy.Nginx, false, "/books")]
    [InlineData(ForwardAuthProxy.NginxProxyManager, false, "/books")]
    [InlineData(ForwardAuthProxy.Traefik, false, "/books")]
    [InlineData(ForwardAuthProxy.Caddy, false, "/books")]
    public async Task A_real_proxy_takes_it_and_checks_with_HomePort(ForwardAuthProxy proxy, bool byRules, string basePath = "")
    {
        await using var backend = await GateBackend.StartAsync();
        var backendUrl = backend.Url.TrimEnd('/') + basePath;
        var check = new SeenCheck();
        using var factory = new HomePortFactory
        {
            Settings = [("HomePort:PublicUrl", "https://portal.example.com"), (SharedCookie.Setting, SharedCookie.Domain)],
            TestServices = services => services.AddSingleton<IStartupFilter>(check),
        };
        factory.UseKestrel(0);
        factory.StartServer();
        var homePort = new Uri(factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
        var user = await factory.AddUserAsync("proxy-user", GroupLevels.PowerUser);
        var tooLow = await factory.AddUserAsync("proxy-low", GroupLevels.User);
        await factory.UpdateAsync(async db =>
        {
            foreach (var account in await db.Users.ToListAsync(Cancel))
            {
                account.PasswordHash = LocalPasswords.Hash(account, Password);
            }

            await new SettingsStore(db, TimeProvider.System).SaveAsync(GateSettings.Section, new GateSettings { Hosts = [Host] }, Cancel);
            db.GatedApps.Add(new GatedApp
            {
                Host = Host, BackendUrl = backendUrl, AllowLocalBackend = true, MinGroupId = GroupLevels.PowerUser,
                PathRules = byRules ? [new() { Prefix = "/public", Access = GatePathAccess.Public }] : [],
            });
            await db.SaveChangesAsync(Cancel);
        });
        await factory.Services.GetRequiredService<GateConfig>().ReloadAsync(Cancel);

        var cookies = await CookiesAsync(homePort, user);
        var tooLowCookies = await CookiesAsync(homePort, tooLow);
        var (text, problem) = ForwardAuthSnippet.Build(proxy, new ForwardAuthApp(Host, byRules ? null : GroupLevels.PowerUser, backendUrl), $"http://127.0.0.1:{homePort.Port}");
        Assert.Null(problem);
        await using var running = await RunningProxy.StartAsync(proxy, text!, new Uri(backend.Url).Port);

        var (status, location, seen) = await running.GetAsync("/calendar?week=2", cookies);
        Assert.True(status == HttpStatusCode.OK, $"{status} {await running.LogsAsync()}");
        Assert.Equal(user.Username, seen["remote-user"]);
        Assert.Equal("Power User", seen["remote-groups"]);
        Assert.Equal(basePath + "/calendar?week=2", running.Asked);
        Assert.False(Has(seen, "remote_user") || Has(seen, "remote.user"), "Another spelling came through.");

        (status, location, _) = await running.GetAsync("/calendar?week=2", null);
        Assert.Equal(HttpStatusCode.Redirect, status);
        Assert.Equal("https://portal.example.com/signin?rd=" + Uri.EscapeDataString($"https://{Host}/calendar?week=2"), location);

        (status, _, _) = await running.GetAsync("/", tooLowCookies);
        Assert.Equal(HttpStatusCode.Forbidden, status);

        if (basePath.Length > 0)
        {
            // However it's written, the rest of the app's server stays out of reach: it's refused, or the proxy tidied it up
            // (Traefik does) before both HomePort's check and the app got it.
            foreach (var above in new[]
                     {
                         "/../admin", "/%2e%2e/admin", "/calendar/../../admin", "/..%2Fadmin", "/calendar%2f..%2f..%2fadmin", "/..%5Cadmin", "/..;/admin", "/%2e%2e;a=b/admin",
                     })
            {
                check.Page = null;
                (status, location, _) = await running.GetAsync(above, cookies);
                Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest ||
                    (status == HttpStatusCode.OK && running.Target == basePath + check.Page && !GatePaths.MayClimb(running.Target)),
                    $"{above}: {status} {location}, checked {check.Page}, the app got {running.Target}");
            }

            (status, _, _) = await running.GetAsync("/a..b;v=1/c", cookies);
            Assert.Equal((HttpStatusCode.OK, basePath + "/a..b;v=1/c"), (status, running.Asked));
        }

        if (byRules)
        {
            if (proxy is ForwardAuthProxy.Nginx or ForwardAuthProxy.NginxProxyManager)
            {
                // The app gets the path HomePort checked, not nginx's reading of it.
                await running.GetAsync("/calendar%2Fweek", cookies);
                Assert.Equal(basePath + "/calendar%2Fweek", running.Asked);
            }

            // Nobody is signed in here, so nothing HomePort says replaces the browser's own claims: they have to go.
            (status, _, seen) = await running.GetAsync("/public/page", null);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.DoesNotContain(seen, header => header.Key.Replace('_', '-').Replace('.', '-').StartsWith("remote-", StringComparison.Ordinal) && header.Value.Length > 0);
        }

        static bool Has(Dictionary<string, string> headers, string name) => headers.TryGetValue(name, out var value) && value.Length > 0;
    }

    private static async Task<string> CookiesAsync(Uri homePort, User user)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = homePort };
        client.DefaultRequestHeaders.Host = "portal.example.com";
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        using var response = await SigninFixture.CompatLoginAsync(client, SigninFixture.NewIp(), ("username", user.Username), ("password", Password));
        // Only the shared cookie reaches an app's host in a browser.
        var (name, value) = SigninFixture.FindCookie(response, CompatKeys.CookiePrefix) ?? throw new InvalidOperationException($"No shared cookie: {response.StatusCode}");
        return $"{name}={value}";
    }

    /// <summary>Notes which page the proxy named to HomePort's check.</summary>
    private sealed class SeenCheck : IStartupFilter
    {
        public string? Page { get; set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, following) =>
            {
                if (http.Request.Path == "/auth/check")
                {
                    Page = http.Request.Headers["X-Forwarded-Uri"].ToString();
                }

                return following(http);
            });
            next(app);
        };
    }

    /// <summary>One proxy container with the snippet in the smallest configuration around it.</summary>
    private sealed class RunningProxy(string name, string folder, int port, string certificate) : IAsyncDisposable
    {
        /// <summary>The path and query the app last got.</summary>
        public string? Asked { get; private set; }

        /// <summary>The same, exactly as it arrived.</summary>
        public string? Target { get; private set; }

        public static async Task<RunningProxy> StartAsync(ForwardAuthProxy proxy, string snippet, int backendPort)
        {
            var folder = Directory.CreateTempSubdirectory("homeport-proxy-").FullName;
            var port = FreePort();
            var certificate = await WriteCertificateAsync(folder);
            var name = "homeport-proxy-" + Guid.NewGuid().ToString("N")[..12];
            const string Certificate = "ssl_certificate /conf/cert.pem;\n    ssl_certificate_key /conf/key.pem;";
            string[] command;
            switch (proxy)
            {
                case ForwardAuthProxy.Nginx:
                    await WriteAsync("nginx.conf", Nginx(snippet.Replace("listen 443 ssl;", $"listen 127.0.0.1:{port} ssl;", StringComparison.Ordinal)
                        .Replace("# Your ssl_certificate and ssl_certificate_key lines go here.", Certificate, StringComparison.Ordinal)));
                    command = ["nginx:1.30.9", "nginx", "-c", "/conf/nginx.conf", "-g", "daemon off;"];
                    break;
                case ForwardAuthProxy.NginxProxyManager:
                    // The variables Nginx Proxy Manager sets from the Details tab, before what's in Advanced.
                    await WriteAsync("nginx.conf", Nginx($"server {{\n    set $forward_scheme http;\n    set $server \"127.0.0.1\";\n    set $port {backendPort};\n    listen 127.0.0.1:{port} ssl;\n    server_name {Host};\n    {Certificate}\n{snippet}\n}}"));
                    command = ["nginx:1.30.9", "nginx", "-c", "/conf/nginx.conf", "-g", "daemon off;"];
                    break;
                case ForwardAuthProxy.Traefik:
                    await WriteAsync("dynamic.yml", snippet.Replace("      # Add entryPoints and tls as your other routers have them.", "      entryPoints: [\"https\"]\n      tls: {}", StringComparison.Ordinal) +
                        "tls:\n  certificates:\n    - certFile: /conf/cert.pem\n      keyFile: /conf/key.pem\n");
                    command = ["traefik:v3.8.3", $"--entryPoints.https.address=127.0.0.1:{port}", "--providers.file.filename=/conf/dynamic.yml", "--log.level=INFO"];
                    break;
                default:
                    await WriteAsync("Caddyfile", $"{{\n    admin off\n    auto_https off\n    default_bind 127.0.0.1\n}}\n" +
                        snippet.Replace($"{Host} {{", $"https://{Host}:{port} {{\n    tls /conf/cert.pem /conf/key.pem", StringComparison.Ordinal));
                    command = ["caddy:2.11.9", "caddy", "run", "--config", "/conf/Caddyfile", "--adapter", "caddyfile"];
                    break;
            }

            var running = new RunningProxy(name, folder, port, certificate);
            try
            {
                await DockerAsync(["run", "-d", "--name", name, "--network", "host", "-v", $"{folder}:/conf:ro", .. command]);
                await running.WaitAsync();
                return running;
            }
            catch
            {
                await running.DisposeAsync();
                throw;
            }

            async Task WriteAsync(string file, string text)
            {
                var path = Path.Combine(folder, file);
                await File.WriteAllTextAsync(path, text, Cancel);
            }

            static string Nginx(string servers) => $"error_log stderr info;\nevents {{ }}\nhttp {{\n{servers}\n}}\n";
        }

        /// <summary>A browser's request that also claims to be someone, in every spelling.</summary>
        public async Task<(HttpStatusCode Status, string? Location, Dictionary<string, string> Seen)> GetAsync(string path, string? cookies)
        {
            using var client = Client();
            using var request = new HttpRequestMessage(HttpMethod.Get,
                // As written: a browser would resolve .. in it first.
                new Uri($"https://{Host}:{port}{path}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
            request.Headers.Host = Host;
            foreach (var claim in new[] { "Remote-User", "Remote-Email", "Remote-Groups", "Remote-Name", "Remote_User", "Remote_Groups", "Remote.User" })
            {
                request.Headers.TryAddWithoutValidation(claim, "admin");
            }

            // Neither may a browser name another app, page or address.
            request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "other.example.com");
            request.Headers.TryAddWithoutValidation("X-Original-URI", "/public/page");
            request.Headers.TryAddWithoutValidation("X-Forwarded-Uri", "/public/page");
            if (cookies is not null)
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookies);
            }

            using var response = await client.SendAsync(request, Cancel);
            var body = await response.Content.ReadAsStringAsync(Cancel);
            Asked = response.StatusCode == HttpStatusCode.OK && JsonElement.Parse(body) is var answer ? answer.GetProperty("path").GetString() + answer.GetProperty("query").GetString() : null;
            Target = response.StatusCode == HttpStatusCode.OK ? JsonElement.Parse(body).GetProperty("target").GetString() : null;
            var seen = response.StatusCode == HttpStatusCode.OK
                ? JsonElement.Parse(body).GetProperty("headers").EnumerateObject().ToDictionary(h => h.Name, h => h.Value.GetString() ?? string.Empty)
                : [];
            return (response.StatusCode, response.Headers.Location?.OriginalString, seen);
        }

        public async Task<string> LogsAsync() => await DockerAsync(["logs", name]);

        private HttpClient Client() => new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(IPAddress.Loopback, port, token);
                return new NetworkStream(socket, ownsSocket: true);
            },
            SslOptions = new() { RemoteCertificateValidationCallback = (_, shown, _, _) => shown?.GetCertHashString(HashAlgorithmName.SHA256) == certificate },
        });

        // Up once it answers this host with anything but "no such site"; the first start also pulls the image.
        private async Task WaitAsync()
        {
            using var client = Client();
            var last = "nothing";
            for (var tries = 0; ; tries++)
            {
                try
                {
                    using var response = await client.GetAsync(new Uri($"https://{Host}:{port}/"), Cancel);
                    if (response.StatusCode is HttpStatusCode.Redirect)
                    {
                        return;
                    }

                    last = response.StatusCode.ToString();
                }
                catch (HttpRequestException exception)
                {
                    // Not listening yet.
                    last = exception.ToString();
                }

                if (tries == 60 || (await DockerAsync(["inspect", "-f", "{{.State.Running}}", name])).Trim() != "true")
                {
                    throw new InvalidOperationException($"The proxy didn't start. Last answer: {last}\n{await LogsAsync()}");
                }

                await Task.Delay(500, Cancel);
            }
        }

        private static async Task<string> WriteCertificateAsync(string folder)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={Host}", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(Host);
            request.CertificateExtensions.Add(names.Build());
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            await File.WriteAllTextAsync(Path.Combine(folder, "cert.pem"), certificate.ExportCertificatePem(), Cancel);
            await File.WriteAllTextAsync(Path.Combine(folder, "key.pem"), key.ExportPkcs8PrivateKeyPem(), Cancel);
            return certificate.GetCertHashString(HashAlgorithmName.SHA256);
        }

        private static int FreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static async Task<string> DockerAsync(string[] args)
        {
            var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the docker CLI.");
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(CancellationToken.None);
            // A container's log is on both.
            return process.ExitCode == 0 ? await output + (args[0] == "logs" ? await error : string.Empty)
                : throw new InvalidOperationException($"docker {args[0]} failed ({process.ExitCode}): {await error}");
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await DockerAsync(["rm", "-f", name]);
            }
            catch (InvalidOperationException)
            {
                // It never started.
            }

            Directory.Delete(folder, recursive: true);
        }
    }
}
