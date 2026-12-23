using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Dock;

/// <summary>What the admin ticked on the pairing screen.</summary>
internal sealed record DockRequest(IReadOnlyList<string> Capabilities, IReadOnlyList<string> Permissions, IReadOnlyList<string> Sandbox, bool WeakerIsolationAccepted)
{
    /// <summary>The surfaces ticked (protocol §8.3); asked for only with the <c>surfaces</c> capability.</summary>
    public IReadOnlyList<string> Surfaces { get; init; } = [];

    public bool GatedAcknowledged { get; init; }

    public bool Gated { get; init; }
}

/// <summary>A pairing on its way through the app's approval page (protocol §10.2), bound to the admin and their session.</summary>
internal sealed record PendingDock(byte[] StateHash, int UserId, string SessionId, Uri Host, DockManifest Manifest, DockRequest Request, Tab Draft, DateTime Created);

/// <summary>
/// The <c>state</c> of pairings in progress: 32 random bytes, kept only as a SHA-256 hash, in memory, for 10 minutes,
/// used once, and only by the admin and session that started it (protocol §10.2, §10.4).
/// </summary>
internal sealed class DockPairing(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>Where the app sends the admin back to: the fixed <c>return_uri</c> path.</summary>
    public const string ReturnPath = "/admin/dock/return";

    private const int MaxPending = 64;

    private readonly ConcurrentDictionary<string, PendingDock> _pending = new();

    /// <summary>Stores a pairing for <paramref name="admin"/> and returns its <c>state</c>.</summary>
    public string Start(CurrentUser admin, Uri host, DockManifest manifest, DockRequest request, Tab draft)
    {
        Sweep();
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(state));
        _pending[Convert.ToHexString(hash)] = new PendingDock(hash, admin.Id!.Value, admin.SessionId!, host, manifest, request, draft, Now);
        return state;
    }

    /// <summary>The pairing <paramref name="state"/> names, for <paramref name="caller"/> only, without using it up.</summary>
    public PendingDock? Peek(string? state, CurrentUser caller) => Find(state, caller, take: false);

    /// <summary>The pairing <paramref name="state"/> names, for <paramref name="caller"/> only; it can't be used again.</summary>
    public PendingDock? Take(string? state, CurrentUser caller) => Find(state, caller, take: true);

    /// <summary>
    /// The app's approval page with the parameters of protocol §10.2. <c>host_origin</c> is HomePort's origin and
    /// <c>return_uri</c> the fixed path on it; the capabilities and browser features are those ticked.
    /// </summary>
    public static string PairingUrl(Uri host, DockManifest manifest, DockRequest request, string state)
    {
        var origin = DockRules.Origin(host);
        var url = manifest.Origin + manifest.PairingPath;
        (string Name, string Value)[] parameters =
        [
            ("dock", "1"),
            ("host_origin", origin),
            ("host_name", "HomePort"),
            ("return_uri", origin + ReturnPath),
            ("state", state),
            ("capabilities", DockRules.Join(request.Capabilities)),
        ];
        // Since 1.1: the surfaces asked for (with the surfaces capability), and the browser features the frame would get,
        // so the app's admin sees them too (§10.2).
        if (request.Capabilities.Contains("surfaces"))
        {
            parameters = [.. parameters, ("surfaces", DockRules.Join(DockGrants.Known(request.Surfaces, DockGrants.Surfaces).Where(name => manifest.Surfaces.Any(s => s.Name == name))))];
        }

        var permissions = DockGrants.Known(request.Permissions, DockGrants.Permissions).ToList();
        if (permissions.Count > 0)
        {
            parameters = [.. parameters, ("permissions", DockRules.Join(permissions))];
        }

        if (request.Gated)
        {
            parameters = [.. parameters, ("gated", "1")];
        }

        var query = string.Join('&', parameters.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));
        return url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + query;
    }

    private PendingDock? Find(string? state, CurrentUser caller, bool take)
    {
        if (string.IsNullOrEmpty(state) || state.Length > 100 || caller.Id is not { } userId || caller.SessionId is not { } sessionId)
        {
            return null;
        }

        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(state));
        var key = Convert.ToHexString(hash);
        if (_pending.GetValueOrDefault(key) is not { } found || !CryptographicOperations.FixedTimeEquals(found.StateHash, hash))
        {
            return null;
        }

        if (Now - found.Created > Lifetime)
        {
            _pending.TryRemove(key, out _);
            return null;
        }

        if (found.UserId != userId || found.SessionId != sessionId)
        {
            return null;
        }

        // Used once: of two requests racing with the same state, only one gets it.
        return !take || _pending.TryRemove(new KeyValuePair<string, PendingDock>(key, found)) ? found : null;
    }

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Drops expired pairings, and the oldest ones past <see cref="MaxPending"/>.</summary>
    private void Sweep()
    {
        foreach (var (key, pending) in _pending)
        {
            if (Now - pending.Created > Lifetime)
            {
                _pending.TryRemove(key, out _);
            }
        }

        foreach (var (key, _) in _pending.OrderBy(p => p.Value.Created).Take(Math.Max(0, _pending.Count - MaxPending + 1)))
        {
            _pending.TryRemove(key, out _);
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
