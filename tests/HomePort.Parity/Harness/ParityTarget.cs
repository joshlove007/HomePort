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

        var hasToken = snapshot.CookiesSet().Any(c => c.Name.StartsWith("organizr_token_", StringComparison.Ordinal));
        if (IsHomePort && snapshot.Status == 200 && !hasToken)
        {
            Assert.Skip("HomePort's sign-in doesn't issue the organizr_token_<uuid> cookie yet (auth-and-sso.md §4).");
        }

        if (snapshot.Status != 200 || !hasToken)
        {
            throw new InvalidOperationException($"{Name}: signing in as {username} failed: {snapshot}");
        }

        return snapshot.CookieHeader();
    }
}
