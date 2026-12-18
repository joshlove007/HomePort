using System.Text;

namespace HomePort.Parity;

/// <summary>A request sent to every target. Sign-in and the API key are resolved per target, since each has its own session.</summary>
public sealed record ParityRequest(HttpMethod Method, string Path)
{
    /// <summary>Sign in as this fake user first (on each target) and send its cookies.</summary>
    public string? As { get; init; }

    /// <summary>Send the install's API key in the <c>Token</c> header.</summary>
    public bool WithApiKey { get; init; }

    /// <summary>A literal <c>Cookie</c> header, for stale or forged cookies. Added after the signed-in cookies.</summary>
    public string? Cookie { get; init; }

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>A JSON body (<c>application/json</c>).</summary>
    public string? Json { get; init; }

    /// <summary>A form body (<c>application/x-www-form-urlencoded</c>).</summary>
    public IReadOnlyDictionary<string, string>? Form { get; init; }

    public static ParityRequest Get(string path) => new(HttpMethod.Get, path);

    public static ParityRequest Post(string path) => new(HttpMethod.Post, path);

    public static ParityRequest Put(string path) => new(HttpMethod.Put, path);

    public static ParityRequest Delete(string path) => new(HttpMethod.Delete, path);

    public HttpRequestMessage ToMessage(string? sessionCookies, string apiKey)
    {
        // Relative to the client's base address; Organizr and HomePort both serve /api/v2 at the root.
        var message = new HttpRequestMessage(Method, new Uri(Path.TrimStart('/'), UriKind.Relative));
        var cookies = string.Join("; ", new[] { sessionCookies, Cookie }.Where(c => !string.IsNullOrEmpty(c)));
        if (cookies.Length > 0)
        {
            message.Headers.Add("Cookie", cookies);
        }

        if (WithApiKey)
        {
            message.Headers.Add("Token", apiKey);
        }

        foreach (var (name, value) in Headers)
        {
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                message.Headers.Host = value;
            }
            else
            {
                message.Headers.TryAddWithoutValidation(name, value);
            }
        }

        if (Json is not null)
        {
            message.Content = new StringContent(Json, Encoding.UTF8, "application/json");
        }
        else if (Form is not null)
        {
            message.Content = new FormUrlEncodedContent(Form);
        }

        return message;
    }

    public override string ToString() => $"{Method} {Path}{(As is null ? "" : $" as {As}")}{(WithApiKey ? " with API key" : "")}";
}
