using System.Net;

namespace HomePort.Integrations.Vaultwarden;

/// <summary>
/// Vaultwarden's health check, <c>GET alive</c> (its wiki, "Using the alive endpoint"): 200 while it runs. Nothing else
/// is asked, and nothing is ever sent but the request itself.
/// </summary>
public sealed class VaultwardenClient(HttpClient http)
{
    public const string AlivePath = "alive";

    /// <summary>
    /// The status Vaultwarden answered with. Throws <see cref="HttpRequestException"/> when it can't be reached and
    /// <see cref="OperationCanceledException"/> when it doesn't answer in time.
    /// </summary>
    public async Task<HttpStatusCode> GetAliveAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AlivePath);
        var answer = await CappedResponse.SendAsync(http, request, 1024, cancellationToken);
        return answer.Status;
    }
}
