using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HomePort.Data;

namespace HomePort.Web.Gate;

/// <summary>The reverse proxies <see cref="ForwardAuthSnippet"/> writes for.</summary>
public enum ForwardAuthProxy
{
    Nginx,
    NginxProxyManager,
    Traefik,
    Caddy,
}

/// <param name="Host">The app's host, such as <c>sonarr.example.com</c>.</param>
/// <param name="Group">The highest group let in, or null to go by the app's own rules on Admin &gt; Gate.</param>
/// <param name="Backend">Where the app listens. Nginx Proxy Manager doesn't need it: it's on the proxy host's Details tab.</param>
/// <param name="AnyCertificate">Take whatever https certificate the app has (<see cref="GatedApp.AcceptAnyCertificate"/>).</param>
public sealed record ForwardAuthApp(string? Host, int? Group, string? Backend, bool AnyCertificate = false);

/// <summary>
/// The reverse proxy configuration for one app behind <c>/auth/check</c>, as docs/forward-auth.md explains it. Names go into
/// it as they are, so only plain ones do: anything a proxy could read as more than a name or an address is refused.
/// </summary>
public static partial class ForwardAuthSnippet
{
    public const string DefaultHomePort = "http://homeport:8080";

    /// <summary>What apps go by to know who's signed in: only HomePort's answer may set them, never the browser.</summary>
    internal static readonly string[] IdentityHeaders = ["Remote-User", "Remote-Email", "Remote-Groups", "Remote-Name"];

    /// <summary>The configuration, or what's wrong with the input.</summary>
    /// <param name="homePort">HomePort's address as the proxy reaches it.</param>
    public static (string? Text, string? Problem) Build(ForwardAuthProxy proxy, ForwardAuthApp app, string? homePort)
    {
        ArgumentNullException.ThrowIfNull(app);
        var host = GateSettings.NormalizeHostName(app.Host ?? string.Empty);
        if (!GateSettings.IsValid(host) || host.StartsWith('*') || host.StartsWith('.'))
        {
            return (null, "Enter the app's host name, like sonarr.example.com.");
        }

        if (Address(homePort) is not { } check)
        {
            return (null, "Enter HomePort's address as your proxy reaches it, like http://homeport:8080, without a path.");
        }

        var backend = Address(app.Backend);
        if (backend is null && proxy != ForwardAuthProxy.NginxProxyManager)
        {
            return (null, "Enter the address where the app listens, like http://192.168.1.10:8989, without a path.");
        }

        var query = app.Group is { } group ? "group=" + group.ToString(CultureInfo.InvariantCulture) : "app=" + host;
        var text = proxy switch
        {
            ForwardAuthProxy.Nginx => Nginx(host, check, query, backend!),
            ForwardAuthProxy.NginxProxyManager => NginxLocations(check, query, "$forward_scheme://$server:$port", https: false),
            ForwardAuthProxy.Traefik => Traefik(host, check, query, backend!, app.AnyCertificate),
            _ => Caddy(host, check, query, backend!, app.AnyCertificate),
        };
        return (text.ReplaceLineEndings("\n").TrimEnd() + "\n", null);
    }

    /// <summary><c>http(s)://host[:port]</c> without anything a proxy could read as something else, or null.</summary>
    internal static string? Address(string? text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || !url.HasValidHost() ||
            url.UserInfo.Length > 0 || url.PathAndQuery != "/" || url.Fragment.Length > 0)
        {
            return null;
        }

        var host = url.HostNameType == UriHostNameType.IPv6 ? $"[{url.HostName().Trim('[', ']')}]" : url.HostName();
        return PlainHost().IsMatch(host) ? $"{url.Scheme}://{host}{(url.IsDefaultPort ? string.Empty : ":" + url.Port.ToString(CultureInfo.InvariantCulture))}" : null;
    }

    // Container names may have an underscore.
    [GeneratedRegex(@"\A(?:[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?|\[[0-9A-Fa-f:.]+\])\z")]
    private static partial Regex PlainHost();

    private static string Nginx(string host, string check, string query, string backend) => $$"""
        server {
            listen 443 ssl;
            server_name {{host}};
            # Your ssl_certificate and ssl_certificate_key lines go here.

        {{Indent(NginxLocations(check, query, backend, backend.StartsWith("https:", StringComparison.Ordinal)), 4)}}
        }
        """;

    private static string NginxLocations(string check, string query, string backend, bool https)
    {
        var text = new StringBuilder("location / {\n    auth_request /homeport-auth;\n    auth_request_set $homeport_signin $upstream_http_x_homeport_signin;\n");
        foreach (var header in IdentityHeaders)
        {
            text.Append(CultureInfo.InvariantCulture, $"    auth_request_set ${Variable(header)} $upstream_http_{header.ToLowerInvariant().Replace('-', '_')};\n");
        }

        text.Append("""
                error_page 401 = @homeport_signin;

                proxy_set_header Host $host;
                proxy_set_header X-Forwarded-For $remote_addr;
                proxy_set_header X-Forwarded-Proto $scheme;
                # Always set all four, so a browser can't send its own. An empty value (a guest) drops the header.

            """.ReplaceLineEndings("\n"));
        foreach (var header in IdentityHeaders)
        {
            text.Append(CultureInfo.InvariantCulture, $"    proxy_set_header {header} ${Variable(header)};\n");
        }

        text.Append("    proxy_http_version 1.1;\n    proxy_set_header Upgrade $http_upgrade;\n    proxy_set_header Connection $http_connection;\n");
        if (https)
        {
            text.Append("    proxy_ssl_server_name on;\n");
        }

        return text.Append($$"""
                proxy_pass {{backend}};
            }

            location = /homeport-auth {
                internal;
                proxy_pass {{check}}/auth/check?{{query}};
                proxy_pass_request_body off;
                proxy_set_header Content-Length "";
                proxy_set_header X-Forwarded-For $remote_addr;
                proxy_set_header X-Forwarded-Proto $scheme;
                proxy_set_header X-Forwarded-Host $host;
                proxy_set_header X-Original-URI $request_uri;
                proxy_set_header X-Forwarded-Uri $request_uri;
                proxy_set_header X-Forwarded-Method $request_method;
            }

            location @homeport_signin {
                return 302 $homeport_signin;
            }
            """.ReplaceLineEndings("\n")).ToString();

        static string Variable(string header) => header.ToLowerInvariant().Replace("remote-", "homeport_", StringComparison.Ordinal);
    }

    private static string Traefik(string host, string check, string query, string backend, bool anyCertificate)
    {
        var name = host.Replace('.', '-');
        var skip = anyCertificate && backend.StartsWith("https:", StringComparison.Ordinal);
        return $$"""
            http:
              middlewares:
                {{name}}-check:
                  forwardAuth:
                    address: "{{check}}/auth/check?{{query}}&redirect=1"
                    authResponseHeaders: [{{string.Join(", ", IdentityHeaders.Select(header => $"\"{header}\""))}}]
                # An empty value removes the header: drop whatever the browser sent before HomePort's answer is copied in.
                {{name}}-clear:
                  headers:
                    customRequestHeaders:
            {{Lines(Spellings.Select(header => $"          {header}: \"\""))}}
              routers:
                {{name}}:
                  # Add entryPoints and tls as your other routers have them.
                  rule: "Host(`{{host}}`)"
                  middlewares: ["{{name}}-clear", "{{name}}-check"]
                  service: {{name}}
              services:
                {{name}}:
                  loadBalancer:
                    servers:
                      - url: "{{backend}}"
            {{(skip ? $"        serversTransport: {name}\n  serversTransports:\n    {name}:\n      insecureSkipVerify: true" : string.Empty)}}
            """;
    }

    private static string Caddy(string host, string check, string query, string backend, bool anyCertificate)
    {
        var proxy = anyCertificate && backend.StartsWith("https:", StringComparison.Ordinal)
            ? $"reverse_proxy {backend} {{\n            transport http {{\n                tls_insecure_skip_verify\n            }}\n        }}"
            : $"reverse_proxy {Plain(backend)}";
        return $$"""
            {{host}} {
                # `route` keeps this order (Caddy otherwise runs forward_auth before request_header):
                # drop whatever the browser sent, then forward_auth copies HomePort's values in.
                route {
            {{Lines(Spellings.Select(header => $"        request_header -{header}"))}}
                    forward_auth {{Plain(check)}} {
                        uri /auth/check?{{query}}&redirect=1
                        # HomePort by its own name; the app's host goes along in X-Forwarded-Host.
                        header_up Host {upstream_hostport}
                        copy_headers {{string.Join(' ', IdentityHeaders)}}
                    }
                    {{proxy}}
                }
            }
            """;
    }

    // Caddy's own way to write an http address.
    private static string Plain(string address) => address.StartsWith("http://", StringComparison.Ordinal) ? address["http://".Length..] : address;

    // Some apps (CGI, PHP, WSGI) read Remote_User and Remote.User as Remote-User. nginx drops such names by itself.
    private static IEnumerable<string> Spellings => [.. IdentityHeaders, .. IdentityHeaders.Select(header => header.Replace('-', '_')), .. IdentityHeaders.Select(header => header.Replace('-', '.'))];

    private static string Lines(IEnumerable<string> lines) => string.Join('\n', lines);

    private static string Indent(string text, int spaces) =>
        Lines(text.ReplaceLineEndings("\n").Split('\n').Select(line => line.Length == 0 ? line : new string(' ', spaces) + line));
}
