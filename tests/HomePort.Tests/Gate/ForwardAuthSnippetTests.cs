using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Gate;

/// <summary>The proxy configuration Admin &gt; Forward auth writes (docs/forward-auth.md). <see cref="ForwardAuthProxyTests"/> runs it in real proxies.</summary>
public sealed class ForwardAuthSnippetTests
{
    private const string HomePort = "http://homeport:8080";
    private static readonly ForwardAuthApp ByGroup = new("sonarr.example.com", GroupLevels.User, "http://sonarr:8989");

    public static TheoryData<ForwardAuthProxy> Proxies => [.. Enum.GetValues<ForwardAuthProxy>()];

    // The examples in the guide and the page say the same: every line of an example is in what the page writes.
    [Theory]
    [InlineData(ForwardAuthProxy.Nginx, "### nginx")]
    [InlineData(ForwardAuthProxy.NginxProxyManager, "### Nginx Proxy Manager")]
    [InlineData(ForwardAuthProxy.Traefik, "### Traefik")]
    [InlineData(ForwardAuthProxy.Caddy, "### Caddy")]
    public void It_has_every_line_of_the_guides_example(ForwardAuthProxy proxy, string heading)
    {
        var guide = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "forward-auth.md")).ReplaceLineEndings("\n");
        var example = guide[guide.IndexOf("\n" + heading + "\n", StringComparison.Ordinal)..].Split("```")[1];
        var text = Text(proxy, ByGroup);
        if (proxy == ForwardAuthProxy.Traefik)
        {
            // The page names everything after the app, so two apps' files don't clash.
            text = text.Replace("sonarr-example-com-check", "homeport", StringComparison.Ordinal).Replace("sonarr-example-com-clear", "homeport-clear", StringComparison.Ordinal)
                .Replace("sonarr-example-com", "sonarr", StringComparison.Ordinal);
        }

        var lines = Lines(text).ToHashSet(StringComparer.Ordinal);
        var missing = Lines(example[(example.IndexOf('\n', StringComparison.Ordinal) + 1)..]).Where(line => !line.StartsWith('#') && !lines.Contains(line)).ToList();
        Assert.Empty(missing);

        static IEnumerable<string> Lines(string text) => text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0);
    }

    [Theory]
    [MemberData(nameof(Proxies))]
    public void An_app_on_the_gate_goes_by_its_own_rules_and_another_by_its_group(ForwardAuthProxy proxy)
    {
        Assert.Contains("/auth/check?app=sonarr.example.com", Text(proxy, ByGroup with { Group = null }), StringComparison.Ordinal);
        Assert.DoesNotContain("group=", Text(proxy, ByGroup with { Group = null }), StringComparison.Ordinal);
        Assert.Contains("/auth/check?group=998", Text(proxy, ByGroup with { Group = GroupLevels.AnySignedIn }), StringComparison.Ordinal);
        Assert.DoesNotContain("app=", Text(proxy, ByGroup), StringComparison.Ordinal);
        // Only proxies that pass the answer on get a redirect; nginx would call it an error.
        Assert.Equal(proxy is ForwardAuthProxy.Traefik or ForwardAuthProxy.Caddy, Text(proxy, ByGroup).Contains("&redirect=1", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Proxies))]
    public void What_a_browser_says_about_who_it_is_never_gets_through(ForwardAuthProxy proxy)
    {
        var text = Text(proxy, ByGroup);
        foreach (var header in new[] { "Remote-User", "Remote-Email", "Remote-Groups", "Remote-Name" })
        {
            var underscore = header.Replace('-', '_');
            var dot = header.Replace('-', '.');
            switch (proxy)
            {
                case ForwardAuthProxy.Traefik:
                    Assert.Contains($"  {header}: \"\"\n", text, StringComparison.Ordinal);
                    Assert.Contains($"  {underscore}: \"\"\n", text, StringComparison.Ordinal);
                    Assert.Contains($"  {dot}: \"\"\n", text, StringComparison.Ordinal);
                    Assert.Contains("middlewares: [\"sonarr-example-com-clear\", \"sonarr-example-com-check\"]", text, StringComparison.Ordinal);
                    break;
                case ForwardAuthProxy.Caddy:
                    Assert.InRange(text.IndexOf($"request_header -{header}\n", StringComparison.Ordinal), 0, text.IndexOf("forward_auth", text.IndexOf("route {", StringComparison.Ordinal), StringComparison.Ordinal));
                    Assert.Contains($"request_header -{underscore}\n", text, StringComparison.Ordinal);
                    Assert.Contains($"request_header -{dot}\n", text, StringComparison.Ordinal);
                    break;
                default:
                    Assert.Matches($@"location / \{{[^}}]*proxy_set_header {header} \$homeport_\w+;", text);
                    break;
            }
        }
    }

    [Theory]
    [InlineData("sonarr.example.com; return 200")]
    [InlineData("sonarr.example.com`) || Host(`other.example.com")]
    [InlineData("sonarr.example.com {\n respond ok\n}")]
    [InlineData("sonarr.example.com\nother.example.com")]
    [InlineData("*.example.com")]
    [InlineData(".example.com")]
    [InlineData("$host")]
    [InlineData("sonarr.example.com/path")]
    [InlineData("sonarr.example.com:443")]
    [InlineData("bücher.example.com")]
    [InlineData("\"")]
    [InlineData("")]
    [InlineData(null)]
    public void A_name_a_proxy_could_read_as_more_is_refused(string? host)
    {
        foreach (var proxy in Enum.GetValues<ForwardAuthProxy>())
        {
            var (text, problem) = ForwardAuthSnippet.Build(proxy, ByGroup with { Host = host }, HomePort);
            Assert.Null(text);
            Assert.StartsWith("Enter the app's host name", problem, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("http://sonarr:8989", "http://sonarr:8989")]
    [InlineData(" https://192.168.1.10/ ", "https://192.168.1.10")]
    [InlineData("http://my_app:80", "http://my_app")]
    [InlineData("http://[fd00:1::5]:8989", "http://[fd00:1::5]:8989")]
    [InlineData("http://name:secret@sonarr:8989", null)]
    [InlineData("http://sonarr:8989/base", null)]
    [InlineData("http://sonarr:8989/?key=secret", null)]
    [InlineData("http://sonarr:8989/#x", null)]
    [InlineData("http://sonarr;x:8989", null)]
    [InlineData("http://{env.SECRET}:8989", null)]
    [InlineData("http://$host:8989", null)]
    [InlineData("ftp://sonarr", null)]
    [InlineData("sonarr:8989", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void An_address_is_only_a_scheme_a_plain_host_and_a_port(string? typed, string? address)
    {
        Assert.Equal(address, ForwardAuthSnippet.Address(typed));
        if (typed != "http://sonarr:8989/base")
        {
            Assert.Equal(address is null, ForwardAuthSnippet.Build(ForwardAuthProxy.Nginx, ByGroup with { Backend = typed }, HomePort).Text is null);
        }

        Assert.Equal(address is null, ForwardAuthSnippet.Build(ForwardAuthProxy.Nginx, ByGroup, typed).Text is null);
    }

    [Theory]
    [InlineData(ForwardAuthProxy.Nginx, "upstream sonarr-example-com {\n    server 192.168.1.20:8080;\n}\n", "proxy_pass http://sonarr-example-com/books$request_uri;")]
    [InlineData(ForwardAuthProxy.NginxProxyManager, "proxy_pass $forward_scheme://$server:$port/books$request_uri;", "location / {")]
    [InlineData(ForwardAuthProxy.Traefik, "    sonarr-example-com-path:\n      addPrefix:\n        prefix: \"/books\"\n  routers:", "\"sonarr-example-com-check\", \"sonarr-example-com-path\"]")]
    [InlineData(ForwardAuthProxy.Caddy, "        rewrite * /books{uri}\n        reverse_proxy 192.168.1.20:8080\n", "    route {\n        # Nobody gets above /books with .. in the address.\n        @above vars_regexp {path} `(^|[/\\\\])\\.\\.([/\\\\]|$)`\n        respond @above 400\n        request_header")]
    public void An_app_under_a_path_gets_it_in_front_of_every_page(ForwardAuthProxy proxy, string first, string second)
    {
        var text = Text(proxy, ByGroup with { Group = null, Backend = "http://192.168.1.20:8080/books/" });
        Assert.Contains(first, text, StringComparison.Ordinal);
        Assert.Contains(second, text, StringComparison.Ordinal);
        Assert.DoesNotContain("8080/books", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://sonarr/books", "server sonarr:443;", "proxy_ssl_name sonarr;")]
    [InlineData("https://[fd00:1::5]:8443/books", "server [fd00:1::5]:8443;", "proxy_ssl_name [fd00:1::5];")]
    public void An_https_app_under_a_path_is_asked_for_by_its_own_name(string backend, string server, string name)
    {
        var text = Text(ForwardAuthProxy.Nginx, ByGroup with { Backend = backend });
        Assert.Contains(server, text, StringComparison.Ordinal);
        Assert.Contains(name, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://sonarr:8989/a;b")]
    [InlineData("http://sonarr:8989/{env.SECRET}")]
    [InlineData("http://sonarr:8989/$host")]
    [InlineData("http://sonarr:8989/a%20b")]
    [InlineData("http://sonarr:8989/a\"b")]
    [InlineData("http://sonarr:8989/a//b")]
    [InlineData("http://sonarr:8989/a\nb")]
    public void A_path_a_proxy_could_read_as_more_is_refused_with_a_way_out(string backend)
    {
        foreach (var proxy in Enum.GetValues<ForwardAuthProxy>())
        {
            var (text, problem) = ForwardAuthSnippet.Build(proxy, ByGroup with { Group = null, Backend = backend }, HomePort);
            Assert.Null(text);
            Assert.StartsWith("This app's local address on Admin > Gate", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void An_app_with_any_certificate_says_so_only_for_https()
    {
        var app = ByGroup with { Backend = "https://sonarr:9898", AnyCertificate = true };
        Assert.Contains("tls_insecure_skip_verify", Text(ForwardAuthProxy.Caddy, app), StringComparison.Ordinal);
        Assert.Contains("insecureSkipVerify: true", Text(ForwardAuthProxy.Traefik, app), StringComparison.Ordinal);
        foreach (var proxy in Enum.GetValues<ForwardAuthProxy>())
        {
            Assert.DoesNotContain("skip", Text(proxy, app with { AnyCertificate = false }), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("skip", Text(proxy, ByGroup with { AnyCertificate = true }), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [MemberData(nameof(Proxies))]
    public void Its_blocks_close(ForwardAuthProxy proxy)
    {
        var text = Text(proxy, ByGroup);
        Assert.Equal(text.Count(c => c == '{'), text.Count(c => c == '}'));
        Assert.DoesNotContain('\t', text);
        Assert.DoesNotContain('\r', text);
        Assert.DoesNotMatch(new Regex(" +\n"), text);
    }

    [Fact]
    public async Task The_page_writes_it_for_the_first_app_and_says_whats_missing()
    {
        using var factory = new HomePortFactory();
        await factory.UpdateAsync(async db =>
        {
            db.GatedApps.Add(new GatedApp
            {
                Host = "wiki.example.com", BackendUrl = "http://192.168.0.20:8080/",
                HeaderRules = [new() { Direction = GateHeaderDirection.Request, Action = GateHeaderAction.Set, Name = "X-Key", Value = "a-value-only-the-gate-sends" }],
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        using var client = await factory.SignedInClientAsync(await factory.AddUserAsync("snippet-admin", GroupLevels.Admin));
        var page = WebUtility.HtmlDecode(await client.GetStringAsync(new Uri("/admin/forward-auth", UriKind.Relative), TestContext.Current.CancellationToken));

        Assert.Contains("proxy_pass http://homeport:8080/auth/check?app=wiki.example.com;", page, StringComparison.Ordinal);
        Assert.Contains("proxy_pass http://192.168.0.20:8080;", page, StringComparison.Ordinal);
        Assert.DoesNotContain("a-value-only-the-gate-sends", page, StringComparison.Ordinal);
        Assert.Contains("HomePort takes everyone for a guest", page, StringComparison.Ordinal);
        Assert.Contains("people aren't sent back to wiki.example.com", page, StringComparison.Ordinal);
        Assert.Contains("HomePort only trusts a proxy on the same machine", page, StringComparison.Ordinal);
    }

    private static string Text(ForwardAuthProxy proxy, ForwardAuthApp app)
    {
        var (text, problem) = ForwardAuthSnippet.Build(proxy, app, HomePort);
        Assert.Null(problem);
        return text!;
    }

    private static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "HomePort.slnx")))
        {
            folder = folder.Parent ?? throw new InvalidOperationException("No repository root");
        }

        return folder.FullName;
    }
}
