using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;

namespace HomePort.Web.Https;

/// <summary>An Admin's last sign-in at the server's own address with nothing but HomePort's own password and code.</summary>
/// <param name="At">The server's address they opened.</param>
/// <param name="From">Their own.</param>
internal sealed record HomeSignInProof(int UserId, string At, string From, DateTime Time);

/// <summary>
/// What shows that there's a way in at home when the name or its certificate breaks (<see cref="HttpsReadiness"/>). In a settings
/// section of its own: the audit log is cleaned up, and a sign-in mustn't change the section with https itself, which may be on trial.
/// </summary>
internal sealed class HomeSignInProofs
{
    public const string Section = "https.home-sign-ins";
    private const int Keep = 20;

    /// <summary>The latest for each Admin and address, newest first.</summary>
    public List<HomeSignInProof> Latest { get; set; } = [];

    /// <summary>After each full password sign-in; only one that counts is kept. Unlocking a screen isn't one, so this is no sign-in hook.</summary>
    public static async Task NoteAsync(HttpContext http, User user, string method, CancellationToken cancellationToken)
    {
        if (method is not (PasswordSignIn.LocalMethod or LocalAccount.Method) || user.GroupId != GroupLevels.Admin || !EdgeRequests.IsLocal(http) ||
            http.Connection.RemoteIpAddress is not { } from || !IPAddress.TryParse(http.Request.Host.Host.Trim('[', ']'), out var at))
        {
            return;
        }

        // Its own context: if this fails, the sign-in's mustn't notice.
        await using var scope = http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var proofs = await store.GetAsync<HomeSignInProofs>(Section, cancellationToken);
        var proof = new HomeSignInProof(user.Id, HostNetworks.Plain(at).ToString(), HostNetworks.Plain(from).ToString(), http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime);
        proofs.Latest = [.. proofs.Latest.Where(one => (one.UserId, one.At) != (proof.UserId, proof.At)).Prepend(proof).Take(Keep)];
        await store.SaveAsync(Section, proofs, cancellationToken);
    }
}
