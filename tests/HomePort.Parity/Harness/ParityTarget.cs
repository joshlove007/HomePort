using System.Text.Json;

namespace HomePort.Parity;

/// <summary>
/// One app under test (an Organizr container or HomePort) seen only through HTTP. <paramref name="isHomePort"/> marks the
/// side being checked against the baselines: HomePort, or the upstream image in a self-check run.
/// </summary>
public sealed class ParityTarget(string name, HttpClient client, FakeInstall install, bool isHomePort = false)
{
    public string Name { get; } = name;

    public HttpClient Client { get; } = client;

    public bool IsHomePort { get; } = isHomePort;

    public async Task<ResponseSnapshot> SendAsync(ParityRequest request, CancellationToken cancellationToken)
    {
        var cookies = request.As is null ? null : await SignInAsync(request.As, cancellationToken);
        using var message = request.ToMessage(cookies, install.ApiKey);
        using var response = await Client.SendAsync(message, cancellationToken);
        return await ResponseSnapshot.ReadAsync(Name, response, cancellationToken);
    }

    /// <summary>
    /// Signs <paramref name="username"/> in with <c>POST /api/v2/login</c> and returns the cookies to send back. Skips the
    /// test when HomePort doesn't have the route yet.
    /// </summary>
    public async Task<string> SignInAsync(string username, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? headers = null)
    {
        var user = install.User(username);
        var login = ParityRequest.Post("/api/v2/login") with
        {
            Json = JsonSerializer.Serialize(new { username = user.Username, password = user.Password }),
            Headers = headers ?? new Dictionary<string, string>(),
        };
        using var message = login.ToMessage(null, install.ApiKey);
        using var response = await Client.SendAsync(message, cancellationToken);
        var snapshot = await ResponseSnapshot.ReadAsync(Name, response, cancellationToken);
        if (IsHomePort)
        {
            ParityAssert.SkipIfMissing(snapshot, login);
        }

        var sessionCookie = $"organizr_token_{install.Uuid}";
        var hasToken = snapshot.CookiesSet().Any(c => c.Name == sessionCookie);
        if (IsHomePort && snapshot.Status == 200 && !snapshot.CookiesSet().Any(c => c.Name.StartsWith("organizr_token_", StringComparison.Ordinal)))
        {
            Assert.Skip("HomePort's sign-in doesn't issue the organizr_token_<uuid> cookie yet (auth-and-sso.md §4).");
        }

        // A token under another name (wrong or missing install uuid) is a real failure, not a feature still to come.
        if (snapshot.Status != 200 || !hasToken)
        {
            throw new InvalidOperationException($"{Name}: signing in as {username} didn't issue {sessionCookie}: {snapshot}");
        }

        return snapshot.CookieHeader();
    }

    /// <summary>
    /// Skips the case while HomePort ignores the install's API key: it answered <paramref name="answer"/> 401 to
    /// <paramref name="request"/> sent with the key, and answers 401 without the key too, so the key made no difference
    /// (no compat API-key handling yet). A key that changes the answer but still gets a 401 is a real failure.
    /// </summary>
    public async Task SkipIfApiKeyIgnoredAsync(ParityRequest request, ResponseSnapshot answer, CancellationToken cancellationToken)
    {
        if (!IsHomePort || !request.WithApiKey || answer.Status != 401)
        {
            return;
        }

        var withoutKey = await SendAsync(request with { WithApiKey = false }, cancellationToken);
        if (withoutKey.Status == 401)
        {
            Assert.Skip($"HomePort doesn't accept the install's API key on {request.Method} {request.Path.Split('?')[0]} yet; this case runs once it does.");
        }
    }
}
