using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePort.Tests.Dock;
using HomePort.Web.Connect;
using Microsoft.AspNetCore.WebUtilities;

namespace HomePort.Tests.Connect;

/// <summary>
/// SHIP's half of C29 (connect-exchange.md): its pairing page with the connect_* parameters, and the exchange, which takes a
/// code once. Everything else (manifest, icon, framing) is <see cref="FakeDockApp"/>'s.
/// </summary>
internal sealed class FakeShip : HttpMessageHandler, IAsyncDisposable
{
    public const string Origin = FakeDockApp.Origin;
    public const string ClientId = "ship-made-client";

    private readonly Dictionary<string, (Dictionary<string, string> Asked, bool Used)> _codes = [];
    private readonly HttpMessageInvoker _app;

    public FakeShip()
    {
        Versions = "[1]";
        _app = new(App.Handler, disposeHandler: false);
    }

    public FakeDockApp App { get; } = new();

    /// <summary>The versions its Dock manifest lists, as JSON; null leaves the member out, as an older SHIP does.</summary>
    public string? Versions
    {
        set => App.Manifest = FakeDockApp.DefaultManifest.Replace("\"test.fake.ship\",", $"\"{ShipConnect.ShipAppId}\"," + (value is null ? null : $"\"ownwatersConnectVersions\": {value},"), StringComparison.Ordinal);
    }

    /// <summary>Runs while SHIP answers an exchange, after it made the secret.</summary>
    public Func<Task>? During { get; set; }

    /// <summary>How often the exchange was called, whatever with.</summary>
    public int Calls { get; private set; }

    /// <summary>Answers an exchange in its place; null lets SHIP answer. Gets how many came before. Throwing here is a connection that failed first.</summary>
    public Func<int, HttpResponseMessage?>? Instead { get; set; }

    /// <summary>Breaks the connection after SHIP did its work.</summary>
    public bool LoseAnswer { get; set; }

    public string ContentType { get; set; } = "application/json";

    /// <summary>Changes a good answer.</summary>
    public Action<Dictionary<string, object?>>? Change { get; set; }

    /// <summary>Changes the text of it, for what JSON written properly can't say.</summary>
    public Func<string, string>? Rewrite { get; set; }

    /// <summary>The bodies of exchanges with a code, as they arrived.</summary>
    public List<string> Exchanges { get; } = [];

    public List<string> Secrets { get; } = [];

    /// <summary>SHIP's admin chooses Allow on the page HomePort opened. Returns the query of the return, which a test may change.</summary>
    public Dictionary<string, string?> Allow(string pairingUrl, string connectResult = "allowed")
    {
        var asked = QueryHelpers.ParseQuery(new Uri(pairingUrl).Query).ToDictionary(p => p.Key, p => p.Value.ToString());
        App.FrameAncestors.Add(asked["host_origin"]);
        var back = new Dictionary<string, string?> { ["state"] = asked["state"], ["result"] = "allowed", ["capabilities"] = asked["capabilities"] };
        if (!asked.ContainsKey("connect_version"))
        {
            return back;
        }

        back["connect_result"] = connectResult;
        if (connectResult == "allowed")
        {
            var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            _codes[code] = (asked, false);
            (back["connect_code"], back["connect_issuer"]) = (code, Origin);
        }

        return back;
    }

    /// <summary>Who answers for its sign-in (the discovery document).</summary>
    public HttpMessageHandler? SignIn { get; set; }

    /// <summary>Answers a read of the discovery document in its place; null lets it answer. Gets the path.</summary>
    public Func<string, HttpResponseMessage?>? SignInDetails { get; set; }

    /// <summary>The addresses its discovery document was read at, with Dock's rules for where HomePort connects.</summary>
    public List<string> SignInReads { get; } = [];

    public static HttpResponseMessage Error(HttpStatusCode status, string error, int? retryAfter = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(new { error }), Encoding.UTF8, "application/json") };
        if (retryAfter is { } seconds)
        {
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
        }

        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (SignIn is not null && request.RequestUri!.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
        {
            SignInReads.Add(request.RequestUri.AbsoluteUri);
            if (SignInDetails?.Invoke(request.RequestUri.AbsolutePath) is { } details)
            {
                return details;
            }

            using var signIn = new HttpMessageInvoker(SignIn, disposeHandler: false);
            return await signIn.SendAsync(request, cancellationToken);
        }

        if (request.RequestUri!.AbsolutePath != ShipExchange.Path)
        {
            return await _app.SendAsync(request, cancellationToken);
        }

        Assert.Equal((HttpMethod.Post, "https", "ship.example.test"), (request.Method, request.RequestUri.Scheme, request.RequestUri.Host));
        Assert.False(request.Headers.Contains("Cookie"));
        Calls++;
        // Before the body is read: as if the connection was never made.
        var before = Exchanges.Count;
        if (Instead?.Invoke(before) is { } instead)
        {
            Exchanges.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return instead;
        }

        var body = await request.Content!.ReadAsStringAsync(cancellationToken);
        Exchanges.Add(body);
        var sent = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal(["version", "code", "verifier", "portal"], sent.EnumerateObject().Select(p => p.Name));
        var code = sent.GetProperty("code").GetString()!;
        if (!_codes.TryGetValue(code, out var entry))
        {
            return Error(HttpStatusCode.BadRequest, "invalid_grant");
        }

        if (entry.Used)
        {
            return Error(HttpStatusCode.BadRequest, "already_used");
        }

        _codes[code] = (entry.Asked, true);
        var asked = entry.Asked;
        var portal = asked["host_origin"];
        if (sent.GetProperty("portal").GetString() != portal ||
            WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(sent.GetProperty("verifier").GetString()!))) != asked["connect_challenge"])
        {
            return Error(HttpStatusCode.BadRequest, "invalid_grant");
        }

        var people = asked["connect_want"] == "sign-in people";
        Secrets.Add("made-by-ship-" + Guid.NewGuid().ToString("N"));
        var answer = new Dictionary<string, object?>
        {
            ["version"] = 1,
            ["issuer"] = Origin,
            ["portal"] = portal,
            ["client"] = new Dictionary<string, object?>
            {
                ["id"] = ClientId,
                ["secret"] = Secrets[^1],
                ["redirectUri"] = portal + asked["connect_callback"],
                ["signedOutUri"] = portal + asked["connect_signed_out"],
                ["backChannelLogoutUri"] = portal + asked["connect_logout"],
            },
            ["scopes"] = new[] { "openid", "profile", "email", "groups" },
            ["people"] = people,
            ["fullApp"] = asked.GetValueOrDefault("fullApp") == "1",
        };
        Change?.Invoke(answer);
        if (During is { } during)
        {
            await during();
        }

        if (LoseAnswer)
        {
            throw new HttpRequestException("The connection broke.");
        }

        var json = JsonSerializer.Serialize(answer);
        var content = new StringContent(Rewrite?.Invoke(json) ?? json, Encoding.UTF8);
        content.Headers.Remove("Content-Type");
        content.Headers.TryAddWithoutValidation("Content-Type", ContentType);
        return new(HttpStatusCode.OK) { Content = content };
    }

    public async ValueTask DisposeAsync()
    {
        _app.Dispose();
        await App.DisposeAsync();
        Dispose();
    }
}
