using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Dock;

/// <summary>What the admin ticked on the pairing screen.</summary>
public sealed record DockRequest(IReadOnlyList<string> Capabilities, IReadOnlyList<string> Permissions, IReadOnlyList<string> Sandbox, bool WeakerIsolationAccepted)
{
    /// <summary>The surfaces ticked (protocol §8.3); asked for only with the <c>surfaces</c> capability.</summary>
    public IReadOnlyList<string> Surfaces { get; init; } = [];

    public bool GatedAcknowledged { get; init; }

    public bool Gated { get; init; }
}

/// <summary>A pairing on its way through the app's approval page (protocol §10.2), bound to the admin and their session.</summary>
public sealed record PendingDock(byte[] StateHash, int UserId, string SessionId, Uri Host, DockManifest Manifest, DockRequest Request, Tab Draft, DateTime Created)
{
    /// <summary>It belongs to connecting an app with everything (Connect), which decides when it may be finished: the docking page can't.</summary>
    public bool Connect { get; init; }
}

/// <summary>Where a pairing stands for the admin and session that started it.</summary>
internal enum DockTurn
{
    /// <summary>Not known here, given up, or someone else's.</summary>
    Unknown,

    /// <summary>Waiting to be finished.</summary>
    Open,

    /// <summary>Being finished right now, by another click or tab.</summary>
    Busy,

    /// <summary>Finished: its tab is docked. It never works again.</summary>
    Done,

    /// <summary>Started too long ago, or answered in a way it can't be finished with. What was filled in is still there.</summary>
    Over,
}

/// <summary>
/// The <c>state</c> of pairings in progress: 32 random bytes, kept only as a SHA-256 hash, in memory, for 10 minutes,
/// used once, and only by the admin and session that started it (protocol §10.2, §10.4). Used means docked: a try that
/// fails (the app didn't answer) gives the pairing back, and only one try runs at a time. What the admin had filled in
/// outlives it (<see cref="KeptFor"/>), so they can go back to the tab's editor.
/// </summary>
internal sealed class DockPairing(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long what was filled in stays, for going back to the tab's editor.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromHours(1);

    /// <summary>Where the app sends the admin back to: the fixed <c>return_uri</c> path.</summary>
    public const string ReturnPath = "/admin/dock/return";

    private const int MaxPending = 64;

    private readonly ConcurrentDictionary<string, Entry> _pending = new();

    // What goes back into the tab's editor, by session: the last one counts.
    private readonly ConcurrentDictionary<string, PendingDock> _returning = new();

    private sealed class Entry(PendingDock pending)
    {
        public PendingDock Pending => pending;

        public DockTurn Turn { get; set; } = DockTurn.Open;

        /// <summary>The app's answer came in time (<see cref="Answered"/>).</summary>
        public bool Answered { get; set; }
    }

    /// <summary>Stores a pairing for <paramref name="admin"/> and returns its <c>state</c>.</summary>
    public string Start(CurrentUser admin, Uri host, DockManifest manifest, DockRequest request, Tab draft, bool connect = false)
    {
        Sweep();
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(state));
        _pending[Convert.ToHexString(hash)] = new Entry(new PendingDock(hash, admin.Id!.Value, admin.SessionId!, host, manifest, request, draft, Now) { Connect = connect });
        return state;
    }

    /// <summary>The pairing <paramref name="state"/> names and where it stands, for <paramref name="caller"/> only. Changes nothing.</summary>
    public (DockTurn Turn, PendingDock? Pending) Look(string? state, CurrentUser caller)
    {
        if (Find(state, caller) is not { } entry)
        {
            return (DockTurn.Unknown, null);
        }

        lock (entry)
        {
            return (TurnOf(entry), entry.Pending);
        }
    }

    /// <summary>
    /// Starts finishing a pairing: of two clicks or tabs at the same moment, only one gets <see cref="DockTurn.Open"/>
    /// and goes on. That one always ends it with <see cref="End"/>.
    /// </summary>
    public (DockTurn Turn, PendingDock? Pending) Begin(string? state, CurrentUser caller)
    {
        if (Find(state, caller) is not { } entry)
        {
            return (DockTurn.Unknown, null);
        }

        lock (entry)
        {
            var turn = TurnOf(entry);
            if (turn == DockTurn.Open)
            {
                entry.Turn = DockTurn.Busy;
            }

            return (turn, entry.Pending);
        }
    }

    /// <summary>Whether there is such a pairing at all, whoever's it is: after a restart there's none.</summary>
    public bool Knows(string? state) => state is { Length: > 0 and <= 100 } && _pending.ContainsKey(Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(state))));

    /// <summary>
    /// The app's answer is here, and what has to come before docking may take a while: from now on only <see cref="KeptFor"/>
    /// counts. False when it came too late.
    /// </summary>
    public bool Answered(string? state, CurrentUser caller)
    {
        if (Find(state, caller) is not { } entry)
        {
            return true;
        }

        lock (entry)
        {
            if (TurnOf(entry) == DockTurn.Over)
            {
                return false;
            }

            entry.Answered = true;
            return true;
        }
    }

    /// <summary>
    /// Ends the try <see cref="Begin"/> started: <see cref="DockTurn.Done"/> or <see cref="DockTurn.Over"/> for good, or
    /// <see cref="DockTurn.Open"/> so it can be tried again.
    /// </summary>
    public void End(PendingDock pending, DockTurn turn)
    {
        if (_pending.GetValueOrDefault(Convert.ToHexString(pending.StateHash)) is { } entry)
        {
            lock (entry)
            {
                entry.Turn = turn;
            }
        }
    }

    /// <summary>
    /// Gives a pairing up. With <paramref name="keep"/>, what was filled in waits for <see cref="TakeReturning"/>; false
    /// when there's nothing to go back to (it's docked, being finished, or gone).
    /// </summary>
    public bool GiveUp(string? state, CurrentUser caller, bool keep)
    {
        if (Find(state, caller) is not { } entry)
        {
            return false;
        }

        lock (entry)
        {
            if (entry.Turn is DockTurn.Busy or DockTurn.Done || !Remove(entry))
            {
                return false;
            }
        }

        if (keep)
        {
            _returning[entry.Pending.SessionId] = entry.Pending;
        }

        return true;
    }

    /// <summary>What <paramref name="caller"/> had filled in for the pairing they gave up, once.</summary>
    public PendingDock? TakeReturning(CurrentUser caller) =>
        caller.SessionId is { } session && _returning.TryRemove(session, out var pending) && pending.UserId == caller.Id && Now - pending.Created <= KeptFor ? pending : null;

    /// <summary>
    /// The app's approval page with the parameters of protocol §10.2. <c>host_origin</c> is HomePort's origin and
    /// <c>return_uri</c> the fixed path on it; the capabilities and browser features are those ticked.
    /// </summary>
    /// <param name="extra">More to ask for in the same start (§10.2): another contract's parameters, or the app's own options.</param>
    public static string PairingUrl(Uri host, DockManifest manifest, DockRequest request, string state, IReadOnlyList<(string Name, string Value)>? extra = null)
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

        parameters = [.. parameters, .. extra ?? []];

        var query = string.Join('&', parameters.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));
        return url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + query;
    }

    private Entry? Find(string? state, CurrentUser caller)
    {
        if (string.IsNullOrEmpty(state) || state.Length > 100 || caller.Id is not { } userId || caller.SessionId is not { } sessionId)
        {
            return null;
        }

        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(state));
        var key = Convert.ToHexString(hash);
        if (_pending.GetValueOrDefault(key) is not { } found || !CryptographicOperations.FixedTimeEquals(found.Pending.StateHash, hash))
        {
            return null;
        }

        if (Now - found.Pending.Created > KeptFor)
        {
            Remove(found);
            return null;
        }

        return found.Pending.UserId == userId && found.Pending.SessionId == sessionId ? found : null;
    }

    /// <summary>
    /// Takes a pairing out, unless it's being finished right now. Whoever found it just before (<see cref="Begin"/> looks it
    /// up first and takes its lock after that) sees that it's gone, so it can't be finished any more.
    /// </summary>
    private bool Remove(Entry entry)
    {
        lock (entry)
        {
            if (entry.Turn == DockTurn.Busy || !_pending.TryRemove(Convert.ToHexString(entry.Pending.StateHash), out _))
            {
                return false;
            }

            if (entry.Turn != DockTurn.Done)
            {
                entry.Turn = DockTurn.Unknown;
            }

            return true;
        }
    }

    private DockTurn TurnOf(Entry entry) => entry.Turn == DockTurn.Open && !entry.Answered && Now - entry.Pending.Created > Lifetime ? DockTurn.Over : entry.Turn;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Drops expired pairings, and the oldest ones past <see cref="MaxPending"/>.</summary>
    private void Sweep()
    {
        foreach (var (_, entry) in _pending)
        {
            if (Now - entry.Pending.Created > KeptFor)
            {
                Remove(entry);
            }
        }

        foreach (var (key, pending) in _returning)
        {
            if (Now - pending.Created > KeptFor)
            {
                _returning.TryRemove(key, out _);
            }
        }

        foreach (var (_, entry) in _pending.OrderBy(p => p.Value.Pending.Created).Take(Math.Max(0, _pending.Count - MaxPending + 1)))
        {
            Remove(entry);
        }
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
