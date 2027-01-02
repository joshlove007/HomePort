using System.Security.Cryptography;
using System.Text;
using HomePort.Web.Auth;
using HomePort.Web.Dock;

namespace HomePort.Web.Connect;

/// <summary>The parts one Connect sets up. Each stands alone: what works stays when another one doesn't.</summary>
internal enum ConnectPart
{
    SignIn,
    Docking,
    People,
}

internal enum ConnectState
{
    /// <summary>Not part of this attempt: it works already, or nobody asked for it.</summary>
    NotAsked,
    Waiting,
    Working,
    Done,

    /// <summary>SHIP's admin left it out, or this SHIP can't.</summary>
    LeftOut,
    Problem,
}

/// <summary>What helps when a part isn't done.</summary>
internal enum ConnectNext
{
    None,

    /// <summary>HomePort can repeat just that, without asking SHIP's admin.</summary>
    TryAgain,

    /// <summary>It needs SHIP's page and Allow once more.</summary>
    NewAllow,
}

internal sealed record ConnectStep(ConnectState State, string? Message = null, ConnectNext Next = ConnectNext.None);

/// <summary>What came back from SHIP's page. Values sent twice are null, except for the issuer, which is counted.</summary>
internal sealed record ConnectReturn(
    string? Result, string? Capabilities, string? Surfaces, string? Gated, IReadOnlyList<string> ConnectResult, IReadOnlyList<string> Code, IReadOnlyList<string> Issuer)
{
    // The generated one would print the code.
    public override string ToString() => $"ConnectReturn {{ Result = {Result} }}";
}

/// <summary>
/// One press of <b>Continue to SHIP</b> (C29): one SHIP address, one Dock <c>state</c>, one verifier, at most one code, for
/// one admin in one session. Only in memory, so a restart ends it. Nothing of it goes to the browser but <see cref="Id"/> and the words in
/// <see cref="Steps"/>.
/// </summary>
internal sealed class ShipConnectAttempt
{
    private readonly Lock _lock = new();
    private readonly Dictionary<ConnectPart, ConnectStep> _steps = [];
    private bool _running;

    /// <summary>Names the attempt in HomePort's own address. It isn't the <c>state</c>, and only works in the same session.</summary>
    public required string Id { get; init; }

    public required CurrentUser Admin { get; init; }

    /// <summary>SHIP's address, the only one the code and the verifier go to.</summary>
    public required string Ship { get; init; }

    public required Uri Host { get; init; }

    public required string State { get; init; }

    public required DateTime Created { get; init; }

    public required string TabName { get; init; }

    /// <summary>Whether this asks for sign-in at all, or only docks.</summary>
    public required bool AsksSignIn { get; init; }

    public required bool AsksPeople { get; init; }

    /// <summary>The admin wished for everything inside HomePort.</summary>
    public required bool AsksFullApp { get; init; }

    public required string ProviderId { get; init; }

    public required string RedirectUri { get; init; }

    public required string SignedOutUri { get; init; }

    public required string LogoutUri { get; init; }

    /// <summary>The admin's security stamp when they confirmed it's them: their account must still be the same when sign-in is saved.</summary>
    public required string Stamp { get; init; }

    /// <summary>SHIP sign-in was on already, so a new secret may have ended the one it had.</summary>
    public required bool HadSignIn { get; init; }

    /// <summary>Gone once the code is spent. It never leaves the server but in the exchange.</summary>
    public string? Verifier { get; set; }

    public DateTime? Returned { get; private set; }

    public ConnectReturn? Return { get; private set; }

    /// <summary>The return was looked at, so a second look (Try again) doesn't read it again.</summary>
    public bool Sorted { get; set; }

    public string? Code { get; set; }

    /// <summary>The registration with its secret, between SHIP's answer and saving it.</summary>
    public ShipRegistration? Registration { get; set; }

    /// <summary>SHIP shared its people with this registration.</summary>
    public bool PeopleShared { get; set; }

    /// <summary>SHIP itself said that everything works inside HomePort.</summary>
    public bool FullApp { get; set; }

    /// <summary>Why it ended as a whole, with nothing more to do on it.</summary>
    public string? Ended { get; private set; }

    /// <summary>The work going on, for tests.</summary>
    public Task Work { get; set; } = Task.CompletedTask;

    /// <summary>A step or the end changed.</summary>
    public event Action? Changed;

    public bool Running
    {
        get
        {
            lock (_lock)
            {
                return _running;
            }
        }
    }

    public ConnectStep this[ConnectPart part]
    {
        get
        {
            lock (_lock)
            {
                return _steps.GetValueOrDefault(part) ?? new(ConnectState.NotAsked);
            }
        }

        set
        {
            lock (_lock)
            {
                _steps[part] = value;
            }

            Changed?.Invoke();
        }
    }

    /// <summary>Takes what came back, the first time only: the same return opened in two tabs is one return.</summary>
    public bool Take(ConnectReturn values, DateTime now)
    {
        lock (_lock)
        {
            if (Return is not null || Ended is not null)
            {
                return false;
            }

            (Return, Returned) = (values, now);
            return true;
        }
    }

    /// <summary>Whether the caller may work on it now: one at a time, so a double click sends the code once.</summary>
    public bool TryBegin()
    {
        lock (_lock)
        {
            if (_running || Ended is not null)
            {
                return false;
            }

            _running = true;
            return true;
        }
    }

    public void Finish()
    {
        lock (_lock)
        {
            _running = false;
        }

        Changed?.Invoke();
    }

    /// <summary>Drops what could still be used: the code, the verifier and a secret that wasn't saved.</summary>
    public void Forget()
    {
        Code = null;
        Verifier = null;
        Registration = null;
    }

    public void End(string why)
    {
        Forget();
        lock (_lock)
        {
            Ended ??= why;
        }

        Changed?.Invoke();
    }

    public override string ToString() => $"ShipConnectAttempt {{ Ship = {Ship} }}";
}

/// <summary>The attempts there are, in memory. Each is only found by the admin and session that started it.</summary>
internal sealed class ShipConnectAttempts(TimeProvider time)
{
    /// <summary>How long what came of an attempt can be looked at, and the rest of it repeated.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromHours(1);

    private const int Max = 64;

    private readonly Lock _lock = new();
    private readonly List<ShipConnectAttempt> _attempts = [];

    /// <summary>Held from the "is another SHIP connected?" look until the answer is saved, so two attempts can't both get past it.</summary>
    public SemaphoreSlim OneAtATime { get; } = new(1, 1);

    public static string NewId() => Random(16);

    /// <summary>A verifier: 256 random bits as 43 characters (C10 §3).</summary>
    public static string NewVerifier() => Random(32);

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public void Add(ShipConnectAttempt attempt)
    {
        List<ShipConnectAttempt> gone;
        lock (_lock)
        {
            Sweep();
            // One that's being worked on, or holds a secret that isn't saved yet, isn't dropped for a newer one.
            gone = [.. _attempts.Where(a => !a.Running && a.Registration is null).Take(Math.Max(0, _attempts.Count - Max + 1))];
            _attempts.RemoveAll(gone.Contains);
            _attempts.Add(attempt);
        }

        gone.ForEach(a => a.Forget());
    }

    public ShipConnectAttempt? Find(string? id, CurrentUser caller) => Find(a => Same(a.Id, id), caller);

    public ShipConnectAttempt? FindByState(string? state, CurrentUser caller) => Find(a => Same(a.State, state), caller);

    /// <summary>The SHIP of another attempt that has its registration and only has to save it: that one was first.</summary>
    public string? Claimed(ShipConnectAttempt by)
    {
        lock (_lock)
        {
            Sweep();
            return _attempts.FirstOrDefault(a => a != by && a.Registration is not null && a.Ship != by.Ship)?.Ship;
        }
    }

    /// <summary>
    /// <paramref name="by"/> has a new secret from SHIP, so one that another attempt with the same SHIP still holds stopped
    /// working. That attempt ends, or its Try again would save the old one over the new one.
    /// </summary>
    public void Supersede(ShipConnectAttempt by, string why)
    {
        List<ShipConnectAttempt> others;
        lock (_lock)
        {
            others = [.. _attempts.Where(a => a != by && a.Ship == by.Ship && a.Registration is not null)];
        }

        others.ForEach(a => a.End(why));
    }

    private ShipConnectAttempt? Find(Func<ShipConnectAttempt, bool> which, CurrentUser caller)
    {
        if (caller.Id is null || caller.SessionId is null)
        {
            return null;
        }

        lock (_lock)
        {
            Sweep();
            return _attempts.FirstOrDefault(a => which(a) && a.Admin.Id == caller.Id && a.Admin.SessionId == caller.SessionId);
        }
    }

    private void Sweep()
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var old in _attempts.Where(a => now - a.Created > KeptFor && !a.Running).ToList())
        {
            _attempts.Remove(old);
            old.Forget();
        }
    }

    private static bool Same(string a, string? b) =>
        b is { Length: > 0 and <= 100 } && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Random(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
