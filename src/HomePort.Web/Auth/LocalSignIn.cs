using HomePort.Data;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.Users.Identity;

namespace HomePort.Web.Auth;

/// <summary>
/// What holds off guessing at <c>/signin/local</c>, kept in memory and apart from the normal sign-in's lockouts, so trouble
/// there can't close this door. Each address gets a few tries. The account itself is never locked, or anyone could shut
/// it out; instead every try waits a little longer while tries keep failing, a few seconds at most. Only wrong codes
/// after the right password have a limit for everyone together, which nobody reaches without that password.
/// </summary>
internal sealed class LocalSignInLimits(TimeProvider time)
{
    public const int TriesPerAddress = 10;
    public const int WrongCodes = 10;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan LongestDelay = TimeSpan.FromSeconds(4);

    private const int MaxAddresses = 10_000;
    private const int FreeFailures = 3;

    private readonly Dictionary<string, List<DateTimeOffset>> _tries = new(StringComparer.Ordinal);
    private readonly List<DateTimeOffset> _failures = [];
    private readonly List<DateTimeOffset> _codes = [];
    private string? _codesFor;
    private readonly Lock _lock = new();

    /// <summary>Counts a try from <paramref name="ip"/> before it's checked, so tries at the same moment count too. Null when there were too many, else how long to wait first.</summary>
    public TimeSpan? Start(string? ip)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            var key = AuditAlerts.AddressKey(ip) ?? "unknown";
            if (!_tries.TryGetValue(key, out var tries))
            {
                // Full: the address quiet for longest makes room. Refusing instead would let a crowd close the door.
                if (_tries.Count >= MaxAddresses)
                {
                    _tries.Remove(_tries.MinBy(pair => pair.Value[^1]).Key);
                }

                _tries[key] = tries = [];
            }

            Trim(tries, now);
            if (tries.Count >= TriesPerAddress)
            {
                return null;
            }

            tries.Add(now);
            Trim(_failures, now);
            var over = _failures.Count - FreeFailures;
            return over < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(LongestDelay.TotalSeconds, 0.25 * Math.Pow(2, Math.Min(over, 10))));
        }
    }

    /// <summary>
    /// Counts a code tried after the right password; false when there were too many. Setting the account up again changes
    /// its <paramref name="stamp"/> (also from the command line, another process), and tries against the old one are over.
    /// </summary>
    public bool TryCode(string stamp)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_codesFor != stamp)
            {
                _codes.Clear();
                _codesFor = stamp;
            }

            Trim(_codes, now);
            if (_codes.Count >= WrongCodes)
            {
                return false;
            }

            _codes.Add(now);
            return true;
        }
    }

    public void Failed()
    {
        lock (_lock)
        {
            // Only whether it's a handful or more matters.
            if (_failures.Count >= 50)
            {
                _failures.RemoveAt(0);
            }

            _failures.Add(time.GetUtcNow());
        }
    }

    public void Succeeded(string? ip)
    {
        lock (_lock)
        {
            _tries.Remove(AuditAlerts.AddressKey(ip) ?? "unknown");
            _failures.Clear();
            _codes.Clear();
        }
    }

    private static void Trim(List<DateTimeOffset> times, DateTimeOffset now) => times.RemoveAll(t => now - t >= Window);
}

/// <summary>
/// Signing in at <c>/signin/local</c>: the Local account's user name, password and code together, and one answer for
/// everything that can be wrong. It uses only HomePort's own database, never a directory, SHIP or another provider.
/// </summary>
internal sealed class LocalSignIn(HomePortDb db, PasswordSignIn signIn, LocalSignInLimits limits, TimeProvider time)
{
    public async Task<SignInStatus> SignInAsync(HttpContext http, string? username, string? password, string? code, CancellationToken cancellationToken)
    {
        var ip = PasswordSignIn.ClientIp(http);
        if (limits.Start(ip) is not { } wait)
        {
            return SignInStatus.LockedOut;
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken);
        }

        var fits = username is { Length: > 0 and <= PasswordSignIn.MaxNameLength } && password is { Length: > 0 and <= PasswordSignIn.MaxPasswordLength };
        var account = fits ? await LocalAccount.FindAsync(db, cancellationToken) : null;
        var user = account is not null && AccountLookup.Key(account.Username) == AccountLookup.Key(username!) ? account : null;
        if (user is null)
        {
            // As long as a real check takes, so the answer doesn't tell whether there's a Local account by this name.
            if (fits)
            {
                LocalPasswords.SpendTimeAsIfVerifying(password!);
            }

            return await FailAsync(null, ip, cancellationToken);
        }

        // Everything after this happens under the stamp read with the password: a reset meanwhile wins.
        var stamp = user.SecurityStamp;
        if (!LocalPasswords.Verify(user, password!, out _) || user.Disabled || user.Locked)
        {
            return await FailAsync(user, ip, cancellationToken);
        }

        var used = limits.TryCode(stamp) && await signIn.HasTwoFactorAsync(user, cancellationToken)
            ? await signIn.UseCodeAsync(user, code, stamp, cancellationToken) : SignInStatus.Failed;
        if (used != SignInStatus.Success)
        {
            // Also for a code used already: whoever has the password and an old code may have watched it being typed.
            Audit(user, LocalAccount.WrongCodeAction, ip);
            var failed = await FailAsync(user, ip, cancellationToken);
            return used == SignInStatus.CodeUsed ? used : failed;
        }

        var settings = await signIn.GetSettingsAsync(cancellationToken);
        // Never remembered: it's for getting in, fixing things and leaving.
        var check = new PasswordCheck(SignInStatus.Success, user, LocalAccount.Method) { Stamp = stamp };
        if (!await signIn.CompleteAsync(http, settings, check, string.Empty, remember: false, cancellationToken, code: code))
        {
            return SignInStatus.Failed;
        }

        limits.Succeeded(ip);
        return SignInStatus.Success;
    }

    private async Task<SignInStatus> FailAsync(User? user, string? ip, CancellationToken cancellationToken)
    {
        limits.Failed();
        Audit(user, "signin.failed", ip);
        await db.SaveChangesAsync(cancellationToken);
        return SignInStatus.Failed;
    }

    private void Audit(User? user, string action, string? ip) =>
        db.AuditLog.Add(new AuditEntry { Time = time.GetUtcNow().UtcDateTime, UserId = user?.Id, Username = user?.Username, Action = action, Detail = $"ip={ip}" });
}
