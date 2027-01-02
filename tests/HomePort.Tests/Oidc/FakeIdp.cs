using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Tests.Oidc;

/// <summary>
/// An in-memory OpenID provider at https://idp.test (plus Microsoft Graph) behind a stub HttpMessageHandler: discovery,
/// JWKS, an authorization step the test drives, a token endpoint that checks PKCE and the client credential, userinfo
/// and group membership. All keys and identities are synthetic.
/// </summary>
internal sealed class FakeIdp : HttpMessageHandler
{
    public const string Issuer = "https://idp.test";
    public const string DiscoveryUrl = Issuer + "/.well-known/openid-configuration";
    public const string TokenEndpoint = Issuer + "/token";
    public const string ClientId = "homeport-test-client";
    public const string ClientSecret = "synthetic-client-secret-123";
    public const string AccessToken = "synthetic-access-token";
    private const string KeyId = "test-key";

    private const string SecondKeyId = "test-key-2";

    private readonly RSA _key = RSA.Create(2048);
    private readonly RSA _secondKey = RSA.Create(2048);
    private readonly Dictionary<string, (string Challenge, string Nonce, string RedirectUri)> _codes = [];

    /// <summary>Claims of the person who signs in next (iss, aud, exp, iat and nonce are added).</summary>
    public Dictionary<string, object> Claims { get; set; } = Person("sub-alice", "alice", "alice@example.test");

    public Dictionary<string, object>? UserInfo { get; set; }

    /// <summary>Graph's answer to transitiveMemberOf, as (id, displayName).</summary>
    public List<(string Id, string Name)> GraphGroups { get; } = [];

    /// <summary>Groups per Graph page; more groups than this come with an <c>@odata.nextLink</c>.</summary>
    public int GraphPageSize { get; set; } = 100;

    /// <summary>The 0-based Graph page that answers 503 instead.</summary>
    public int? GraphFailingPage { get; set; }

    /// <summary>The 0-based Graph page that answers something that isn't a group list.</summary>
    public int? GraphMalformedPage { get; set; }

    /// <summary>Every Graph request, with its <c>ConsistencyLevel</c> header.</summary>
    public List<(Uri Url, string? ConsistencyLevel)> GraphRequests { get; } = [];

    /// <summary>Graph's answer to <c>/me</c> (the signed-in person's profile, for <c>otherMails</c>); null answers 404.</summary>
    public object? GraphProfile { get; set; }

    /// <summary>The status <c>/me</c> answers with, for example 503 while Graph is down.</summary>
    public HttpStatusCode GraphProfileStatus { get; set; } = HttpStatusCode.OK;

    /// <summary>A string, or an array for a token issued to several audiences.</summary>
    public object Audience { get; set; } = ClientId;

    /// <summary>The <c>issuer</c> the discovery document and ID tokens name; Entra's includes the tenant id.</summary>
    public string TokenIssuer { get; set; } = Issuer;

    /// <summary>Publish the token endpoint as plain http on a host that isn't this machine.</summary>
    public bool PlainHttpTokenEndpoint { get; set; }

    public string? NonceOverride { get; set; }

    /// <summary>Sign the next ID token with a key the JWKS doesn't publish.</summary>
    public bool SignWithWrongKey { get; set; }

    /// <summary>Also publish a second signing key (a rotation announced ahead).</summary>
    public bool PublishSecondKey { get; set; }

    /// <summary>Sign ID tokens with the second key (published or not).</summary>
    public bool SignWithSecondKey { get; set; }

    /// <summary>More members of the discovery document, for example <c>end_session_endpoint</c>.</summary>
    public Dictionary<string, object> Discovery { get; } = [];

    /// <summary>Every authorization request the person approved, in order.</summary>
    public List<Uri> Authorizations { get; } = [];

    /// <summary>An error the token endpoint answers with instead of tokens.</summary>
    public (HttpStatusCode Status, string Json)? TokenError { get; set; }

    /// <summary>Set to check Entra-style certificate client assertions.</summary>
    public X509Certificate2? ExpectedCertificate { get; set; }

    /// <summary>The client is registered as public: PKCE alone, and a client secret or assertion is refused.</summary>
    public bool PublicClient { get; set; }

    /// <summary>The key list answers 503 (the provider is down).</summary>
    public bool JwksDown { get; set; }

    /// <summary>What the discovery document says for <c>jwks_uri</c>.</summary>
    public string JwksUri { get; set; } = Issuer + "/jwks";

    /// <summary>The discovery document answers 503 (the provider is down).</summary>
    public bool DiscoveryDown { get; set; }

    /// <summary>Other providers by their address: the discovery document there names that one as the issuer.</summary>
    public HashSet<string> Others { get; } = [];

    /// <summary>What answers instead of the discovery document.</summary>
    public Func<HttpResponseMessage>? DiscoveryAnswer { get; set; }

    /// <summary>The discovery document never answers.</summary>
    public bool DiscoveryHangs { get; set; }

    /// <summary>
    /// From now on no discovery document is answered before this many were asked for. Who gives up on the first and asks the next
    /// one then gets all of them in the end, because giving up doesn't end a request: <see cref="DiscoveryApart"/> shows that.
    /// With <paramref name="hold"/>, they aren't answered before that has ended either.
    /// </summary>
    public void AnswerDiscoveryTogether(int requests, Task? hold = null) => _together = new(requests, hold ?? Task.CompletedTask);

    /// <summary>How long after the first of them the last one was asked for, or null when they weren't all.</summary>
    public TimeSpan? DiscoveryApart => _together is { All.Task.IsCompletedSuccessfully: true } together ? together.All.Task.Result : null;

    private Together? _together;

    private sealed class Together(int requests, Task hold)
    {
        public Task Hold => hold;

        private readonly Lock _lock = new();
        private int _asked;
        private long _first;

        public TaskCompletionSource<TimeSpan> All { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TimeSpan> AskedAsync(CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                _asked++;
                if (_asked == 1)
                {
                    _first = System.Diagnostics.Stopwatch.GetTimestamp();
                }

                if (_asked == requests)
                {
                    All.TrySetResult(System.Diagnostics.Stopwatch.GetElapsedTime(_first));
                }
            }

            return All.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>How often a discovery document was asked for.</summary>
    public int DiscoveryRequests => _discoveryRequests;

    private int _discoveryRequests;

    /// <summary>The key list answers 200 with a maintenance page instead of keys.</summary>
    public bool JwksHtml { get; set; }

    /// <summary>What the sign-out address answers a caller without cookies.</summary>
    public Func<Uri, CancellationToken, Task<HttpResponseMessage>>? EndSession { get; set; }

    public int JwksRequests { get; private set; }

    /// <summary>Runs as the token endpoint is called, before it answers.</summary>
    public Func<Task>? BeforeToken { get; set; }

    /// <summary>Runs as any of its addresses is called, before it answers; gets the path.</summary>
    public Func<string, Task>? BeforeAnswer { get; set; }

    public Dictionary<string, string> LastTokenForm { get; private set; } = [];

    public bool GraphCalled { get; private set; }

    public static Dictionary<string, object> Person(string sub, string username, string? email) => new()
    {
        ["sub"] = sub,
        ["preferred_username"] = username,
        ["email"] = email ?? string.Empty,
    };

    /// <summary>The person approves the sign-in at the provider; returns the code HomePort's callback gets.</summary>
    public string Approve(Uri authorizeUrl)
    {
        var query = QueryHelpers.ParseQuery(authorizeUrl.Query);
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal(ClientId, query["client_id"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Authorizations.Add(authorizeUrl);
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        _codes[code] = (query["code_challenge"].ToString(), query["nonce"].ToString(), query["redirect_uri"].ToString());
        return code;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!;
        if (url.Host == "graph.microsoft.com")
        {
            GraphCalled = true;
            Assert.Equal(AccessToken, request.Headers.Authorization?.Parameter);
            return GraphPage(request);
        }

        if (BeforeAnswer is { } before)
        {
            await before(url.AbsolutePath);
        }

        if (url.AbsolutePath == "/token" && BeforeToken is not null)
        {
            await BeforeToken();
        }

        if (url.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _discoveryRequests);
            if (_together is { } together)
            {
                await together.AskedAsync(cancellationToken);
                await together.Hold.WaitAsync(cancellationToken);
            }

            if (DiscoveryHangs)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (DiscoveryAnswer is not null)
            {
                return DiscoveryAnswer();
            }

            if (DiscoveryDown)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
        }

        return url.AbsolutePath switch
        {
            // Any path ending like this, so providers whose issuer has a path (Entra's tenant, Authentik's application) work too.
            var path when path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal) => Json(new Dictionary<string, object>(Discovery)
            {
                ["issuer"] = Others.FirstOrDefault(other => url.AbsoluteUri.StartsWith(other + "/", StringComparison.Ordinal)) ?? TokenIssuer,
                ["authorization_endpoint"] = Issuer + "/authorize",
                ["token_endpoint"] = PlainHttpTokenEndpoint ? "http://idp.test/token" : TokenEndpoint,
                ["userinfo_endpoint"] = Issuer + "/userinfo",
                ["jwks_uri"] = JwksUri,
            }),
            "/jwks" => Jwks(),
            "/token" => Token(await request.Content!.ReadAsStringAsync(cancellationToken)),
            "/userinfo" when UserInfo is not null => Json(UserInfo),
            "/logout" when EndSession is not null => await EndSession(url, cancellationToken),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private HttpResponseMessage Jwks()
    {
        JwksRequests++;
        return JwksDown ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : JwksHtml ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Down for maintenance</html>") }
            : Json(new { keys = PublishSecondKey ? new[] { PublicJwk(_key, KeyId), PublicJwk(_secondKey, SecondKeyId) } : new[] { PublicJwk(_key, KeyId) } });
    }

    private HttpResponseMessage GraphPage(HttpRequestMessage request)
    {
        var url = request.RequestUri!;
        GraphRequests.Add((url, request.Headers.TryGetValues("ConsistencyLevel", out var level) ? level.Single() : null));
        if (url.AbsolutePath == "/v1.0/me")
        {
            return GraphProfileStatus != HttpStatusCode.OK ? new HttpResponseMessage(GraphProfileStatus)
                : GraphProfile is { } profile ? Json(profile)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        var page = int.Parse(QueryHelpers.ParseQuery(url.Query).GetValueOrDefault("$skiptoken", "0").ToString(), System.Globalization.CultureInfo.InvariantCulture);
        if (page == GraphFailingPage)
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        if (page == GraphMalformedPage)
        {
            return Json(new { error = "not a group list" });
        }

        var groups = GraphGroups.Skip(page * GraphPageSize).Take(GraphPageSize).Select(g => new { id = g.Id, displayName = g.Name });
        var next = (page + 1) * GraphPageSize < GraphGroups.Count
            ? $"https://graph.microsoft.com/v1.0/me/transitiveMemberOf/microsoft.graph.group?$count=true&$skiptoken={page + 1}"
            : null;
        return Json(new Dictionary<string, object?> { ["value"] = groups, ["@odata.nextLink"] = next });
    }

    private HttpResponseMessage Token(string body)
    {
        LastTokenForm = QueryHelpers.ParseQuery(body).ToDictionary(p => p.Key, p => p.Value.ToString());
        if (TokenError is { } error)
        {
            return new HttpResponseMessage(error.Status) { Content = new StringContent(error.Json, Encoding.UTF8, "application/json") };
        }

        var form = LastTokenForm;
        if (!_codes.Remove(form.GetValueOrDefault("code") ?? string.Empty, out var issued) ||
            Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form.GetValueOrDefault("code_verifier") ?? string.Empty))) != issued.Challenge ||
            form.GetValueOrDefault("redirect_uri") != issued.RedirectUri ||
            !ClientIsAuthenticated(form))
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant","error_description":"bad code, verifier or client"}""", Encoding.UTF8, "application/json") };
        }

        return Json(new { id_token = IdToken(NonceOverride ?? issued.Nonce), access_token = AccessToken, token_type = "Bearer" });
    }

    private bool ClientIsAuthenticated(Dictionary<string, string> form)
    {
        if (form.GetValueOrDefault("client_id") != ClientId)
        {
            return false;
        }

        if (PublicClient)
        {
            return !form.ContainsKey("client_secret") && !form.ContainsKey("client_assertion");
        }

        if (ExpectedCertificate is null)
        {
            return form.GetValueOrDefault("client_secret") == ClientSecret;
        }

        if (form.ContainsKey("client_secret") || form.GetValueOrDefault("client_assertion_type") != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer")
        {
            return false;
        }

        var parts = (form.GetValueOrDefault("client_assertion") ?? string.Empty).Split('.');
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
        var payload = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!;
        using var publicKey = ExpectedCertificate.GetRSAPublicKey()!;
        return (string?)header["alg"] == "PS256" &&
               (string?)header["x5t#S256"] == Base64Url.EncodeToString(SHA256.HashData(ExpectedCertificate.RawData)) &&
               (string?)payload["aud"] == TokenEndpoint &&
               (string?)payload["iss"] == ClientId &&
               (string?)payload["sub"] == ClientId &&
               publicKey.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    }

    /// <summary>How far its clock is off, for <c>iat</c>.</summary>
    public TimeSpan Clock { get; set; }

    private string IdToken(string nonce)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = new Dictionary<string, object>(Claims)
        {
            ["iss"] = TokenIssuer,
            ["aud"] = Audience,
            ["iat"] = now + (long)Clock.TotalSeconds,
            ["exp"] = now + 300,
            ["nonce"] = nonce,
        };
        return Sign(payload, "JWT", SignWithWrongKey ? null : SignWithSecondKey ? _secondKey : _key, SignWithSecondKey ? SecondKeyId : KeyId);
    }

    /// <summary>
    /// A back-channel logout token from this provider: iss, aud, iat, jti and the logout event, then
    /// <paramref name="claims"/> (a null value removes a member). Signed with the provider's key unless <paramref name="wrongKey"/>.
    /// </summary>
    public string LogoutToken(Dictionary<string, object?> claims, bool wrongKey = false)
    {
        var payload = new Dictionary<string, object>
        {
            ["iss"] = TokenIssuer,
            ["aud"] = ClientId,
            ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["jti"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)),
            ["events"] = new Dictionary<string, object> { ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>() },
        };
        foreach (var (name, value) in claims)
        {
            if (value is null)
            {
                payload.Remove(name);
            }
            else
            {
                payload[name] = value;
            }
        }

        return Sign(payload, "logout+jwt", wrongKey ? null : _key, KeyId);
    }

    /// <summary>The RFC 7638 SHA-256 thumbprint of the first (or second) signing key, worked out here from its numbers.</summary>
    public string Thumbprint(bool second = false)
    {
        var parameters = (second ? _secondKey : _key).ExportParameters(false);
        var canonical = $$"""{"e":"{{Base64Url.EncodeToString(parameters.Exponent)}}","kty":"RSA","n":"{{Base64Url.EncodeToString(parameters.Modulus)}}"}""";
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    // A null key signs with a throwaway one the JWKS doesn't publish.
    private static string Sign(Dictionary<string, object> payload, string type, RSA? key, string keyId)
    {
        var header = new { alg = "RS256", typ = type, kid = keyId };
        var input = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(header)) + "." + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload));
        using var wrongKey = RSA.Create(2048);
        var signature = (key ?? wrongKey).SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return input + "." + Base64Url.EncodeToString(signature);
    }

    private static object PublicJwk(RSA key, string keyId)
    {
        var parameters = key.ExportParameters(false);
        return new { kty = "RSA", use = "sig", alg = "RS256", kid = keyId, n = Base64Url.EncodeToString(parameters.Modulus), e = Base64Url.EncodeToString(parameters.Exponent) };
    }

    private static HttpResponseMessage Json(object value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };

    public void DisposeKey()
    {
        _key.Dispose();
        _secondKey.Dispose();
    }
}

