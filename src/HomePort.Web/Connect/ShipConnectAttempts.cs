using System.Security.Cryptography;
using System.Text;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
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

    /// <summary>The same, once the admin confirmed again that it's them: their account changed meanwhile.</summary>
    Confirm,

    /// <summary>It needs SHIP's page and Allow once more.</summary>
    NewAllow,
}

internal sealed record ConnectStep(ConnectState State, string? Message = null, ConnectNext Next = ConnectNext.None);

/// <summary>
/// How the exchange came out, when that's an outcome the docking is kept after (C29 §6 and §7). There's none until it's sure, and
/// without one no tab is saved: an answer that couldn't be checked to its end is nobody's yes.
/// </summary>
internal enum ConnectOutcome
{
    /// <summary>SHIP was sent no code: sign-in wasn't asked for or allowed, or the code ran out before it could be used.</summary>
    NoExchange,

    /// <summary>SHIP's registration passed every check, and its discovery document names the same SHIP. Saving it is HomePort's own matter.</summary>
    Granted,

    /// <summary>A refusal of §7 that isn't <c>already_used</c>, or a status the contract doesn't have.</summary>
    Refused,

    /// <summary>A <c>500</c>, or no complete answer at all. Also one that HomePort itself lost.</summary>
    Lost,
}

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

    public required string TabName { get; set; }

    /// <summary>SHIP had a docked tab when this began, which is being approved again.</summary>
    public bool WasDocked { get; init; }

    /// <summary>Whether this asks for sign-in at all, or only docks.</summary>
    public required bool AsksSignIn { get; init; }

    public required bool AsksPeople { get; init; }

    /// <summary>SHIP sign-in was looked at when this began, and worked.</summary>
    public bool SignInWorked { get; init; }

    /// <summary>SHIP sign-in was looked at when this began and is on, so this leaves it as it is.</summary>
    public bool KeepsSignIn { get; init; }

    /// <summary>The same for reading SHIP's people, when that was wished for.</summary>
    public bool KeepsPeople { get; init; }

    /// <summary>The admin wished for everything inside HomePort.</summary>
    public required bool AsksFullApp { get; init; }

    public required string ProviderId { get; init; }

    public required string RedirectUri { get; init; }

    public required string SignedOutUri { get; init; }

    public required string LogoutUri { get; init; }

    /// <summary>The admin's security stamp when they confirmed it's them: their account must still be the same when sign-in is saved.</summary>
    public required string Stamp { get; set; }

    /// <summary>SHIP sign-in was on already, so a new secret may have ended the one it had.</summary>
    public required bool HadSignIn { get; set; }

    /// <summary>The code may have reached SHIP, which makes a new secret for it and ends the old one.</summary>
    public bool Sent { get; set; }

    /// <summary>It came back after more than the 10 minutes a pairing lasts.</summary>
    public bool Late { get; set; }

    /// <summary>Ends the attempt on time (<see cref="ShipConnectAttempts.KeptFor"/>).</summary>
    public ITimer? Timer { get; set; }

    /// <summary>Gone once the code is spent. It never leaves the server but in the exchange.</summary>
    public string? Verifier { get; set; }

    public DateTime? Returned { get; private set; }

    public ConnectReturn? Return { get; private set; }

    /// <summary>The return was looked at, so a second look (Try again) doesn't read it again.</summary>
    public bool Sorted { get; private set; }

    public string? Code { get; set; }

    /// <summary>The registration with its secret, between SHIP's answer and saving it.</summary>
    public ShipRegistration? Registration { get; set; }

    /// <summary>SHIP's discovery document was complete and named the same SHIP after the exchange, so it isn't read again.</summary>
    public bool DiscoveryRead { get; set; }

    /// <summary>
    /// The mappings to Admin and Co-Admin that count again because this repaired a sign-in that didn't work; null before it did.
    /// </summary>
    public IReadOnlyList<HeldMapping>? CountAgain { get; set; }

    /// <summary>
    /// Written down before anything else that can fail, and read by every later try. In memory as the attempt itself: after a
    /// restart there's neither, so nothing is docked either.
    /// </summary>
    public ConnectOutcome? Outcome { get; set; }

    /// <summary>SHIP shared its people with this registration.</summary>
    public bool PeopleShared { get; set; }

    /// <summary>Whether SHIP itself said that everything works inside HomePort; null when its answer never came.</summary>
    public bool? FullApp { get; set; }

    /// <summary>The tab this attempt added, as it was saved (<see cref="DockConnect.VersionAsync"/>). None when it was there before.</summary>
    public (int Id, string Version)? AddedTab { get; set; }

    /// <summary><see cref="AddedTab"/>, when this ended because SHIP named another address after the docking: the page offers to remove it.</summary>
    public (int Id, string Version)? RemovableTab { get; set; }

    /// <summary>The admin removed it on the page.</summary>
    public bool TabRemoved { get; private set; }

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

    /// <summary>What to add wherever sign-in wasn't saved: whether the one that was there may have stopped (C29 §8).</summary>
    public string OldSecret => HadSignIn && Sent && this[ConnectPart.SignIn].State != ConnectState.Done
        ? " SHIP may have made a new secret already, so signing in with SHIP may have stopped working until this is done. Other ways to sign in aren't affected."
        : string.Empty;

    /// <summary>Whether anything of it could still be used or repeated.</summary>
    public bool Open => Ended is null && (Return is null || Code is not null || Verifier is not null || Registration is not null ||
        Enum.GetValues<ConnectPart>().Any(p => this[p] is { State: ConnectState.Waiting or ConnectState.Working } or { Next: ConnectNext.TryAgain or ConnectNext.Confirm }));

    /// <summary>The return was looked at. Its code is in <see cref="Code"/> now, when it's one to use, and nowhere else.</summary>
    public void SortedOut()
    {
        DropReturnedCode();
        Sorted = true;
    }

    private void DropReturnedCode()
    {
        lock (_lock)
        {
            Return = Return is null ? null : Return with { Code = [] };
        }
    }

    /// <summary>Drops what could still be used: the code, the verifier and a secret that wasn't saved.</summary>
    public void Forget()
    {
        Code = null;
        Verifier = null;
        Registration = null;
        DropReturnedCode();
    }

    public void RemovedTab()
    {
        (RemovableTab, TabRemoved) = (null, true);
        Changed?.Invoke();
    }

    /// <param name="superseded">A newer attempt took over, and that one says how sign-in is.</param>
    public void End(string why, bool superseded = false)
    {
        why += superseded ? string.Empty : OldSecret;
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

    /// <summary>What ended attempts still have to say in the audit log.</summary>
    public AuditLater Later { get; } = new(time);

    public static string NewId() => Random(16);

    /// <summary>A verifier: 256 random bits as 43 characters (C10 §3).</summary>
    public static string NewVerifier() => Random(32);

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public void Add(ShipConnectAttempt attempt)
    {
        Sweep();
        List<ShipConnectAttempt> gone;
        lock (_lock)
        {
            // One that's being worked on, or holds a secret that isn't saved yet, isn't dropped for a newer one.
            gone = [.. _attempts.Where(a => !a.Running && a.Registration is null).Take(Math.Max(0, _attempts.Count - Max + 1))];
            _attempts.RemoveAll(gone.Contains);
            _attempts.Add(attempt);
        }

        gone.ForEach(a => Close(a, "HomePort only keeps so many of these at once, so this one is over. Start again."));
        attempt.Timer = time.CreateTimer(_ => Expire(attempt), null, KeptFor, Timeout.InfiniteTimeSpan);
    }

    public ShipConnectAttempt? Find(string? id, CurrentUser caller) => Find(a => Same(a.Id, id), caller);

    public ShipConnectAttempt? FindByState(string? state, CurrentUser caller) => Find(a => Same(a.State, state), caller);

    /// <summary>
    /// <paramref name="by"/>'s code may have reached SHIP, whatever came back, so a secret another attempt with the same SHIP
    /// still holds may be dead: that one ends, or its Try again would save it. So does an earlier one that could still get one.
    /// </summary>
    public void Supersede(ShipConnectAttempt by)
    {
        List<ShipConnectAttempt> others;
        lock (_lock)
        {
            others = [.. _attempts.Where(a => a != by && a.Ship == by.Ship && (a.Registration is not null || (a.Verifier is not null && a.Created <= by.Created)))];
        }

        others.ForEach(a => a.End("SHIP was connected again meanwhile, so this one is out of date.", superseded: true));
    }

    /// <summary>Ends one whose time is up, and says so. False while it's still being worked on.</summary>
    public bool Expire(ShipConnectAttempt attempt)
    {
        if (attempt.Running)
        {
            // A moment later: what runs now began in time, and takes minutes at most.
            attempt.Timer?.Change(TimeSpan.FromSeconds(15), Timeout.InfiniteTimeSpan);
            return false;
        }

        lock (_lock)
        {
            _attempts.Remove(attempt);
        }

        Close(attempt, "This was more than an hour ago, so HomePort dropped what it still had of it. Start again.");
        return true;
    }

    /// <summary>Whether SHIP may have ended <paramref name="providerId"/>'s secret just now, for a new one that's about to be saved.</summary>
    public bool IsReplacing(string providerId)
    {
        lock (_lock)
        {
            return _attempts.Exists(a => a.ProviderId == providerId && a.Running && a.Sent && a[ConnectPart.SignIn].State == ConnectState.Working);
        }
    }

    public bool IsOld(ShipConnectAttempt attempt) => time.GetUtcNow().UtcDateTime - attempt.Created > KeptFor;

    private static void Close(ShipConnectAttempt attempt, string why)
    {
        attempt.Timer?.Dispose();
        if (attempt.Open)
        {
            attempt.End(why);
        }

        attempt.Forget();
    }

    private ShipConnectAttempt? Find(Func<ShipConnectAttempt, bool> which, CurrentUser caller)
    {
        if (caller.Id is null || caller.SessionId is null)
        {
            return null;
        }

        Sweep();
        lock (_lock)
        {
            return _attempts.FirstOrDefault(a => which(a) && a.Admin.Id == caller.Id && a.Admin.SessionId == caller.SessionId);
        }
    }

    private void Sweep()
    {
        List<ShipConnectAttempt> old;
        lock (_lock)
        {
            old = [.. _attempts.Where(a => IsOld(a) && !a.Running)];
        }

        old.ForEach(a => Expire(a));
    }

    private static bool Same(string a, string? b) =>
        b is { Length: > 0 and <= 100 } && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Random(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
