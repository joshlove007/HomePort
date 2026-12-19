using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Admin.Audit;
using HomePort.Web.Settings;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>What one scan of the audit log works with, and where the alerts it finds go.</summary>
internal sealed record ScanContext(HomePortDb Db, SecurityAlertSettings Settings, FailedSignInCounter Failures, Action<SecurityAlert> Raise);

/// <summary>
/// Turns audit entries into alerts. It reads only the action, who did it, the time and HomePort's own parts of the detail
/// (an id, <c>ip=</c>, "on"/"off"); the detail itself never goes into an alert, since it can hold names people typed.
/// </summary>
internal static partial class AuditAlerts
{
    /// <summary>Written by the sign-in when failures lock an account or address out (<c>PasswordSignIn</c>).</summary>
    public const string LockoutAction = "signin.blocked";

    /// <summary>Written when an admin generates a new API key.</summary>
    public const string ApiKeyAction = "config.apikey";

    public static async Task ClassifyAsync(ScanContext scan, AuditEntry entry, CancellationToken cancellationToken)
    {
        switch (entry.Action)
        {
            case "signin.failed":
                FailedSignIn(scan, entry);
                break;
            case LockoutAction:
                scan.Raise(new SecurityAlert(SecurityEvent.FailedSignIns,
                    entry.UserId is null ? $"Sign-in locked for {AddressWords(IpOf(entry.Detail))}" : $"Sign-in locked for {Name(entry.Username)}",
                    $"Too many failed sign-ins locked out {(entry.UserId is null ? "an address" : Name(entry.Username))} " +
                    $"(latest from {AddressWords(IpOf(entry.Detail))}). It unlocks by itself after the lockout time.",
                    entry.Time, $"lockout:{entry.UserId?.ToString(CultureInfo.InvariantCulture) ?? IpOf(entry.Detail) ?? "unknown"}",
                    entry.Username, IpOf(entry.Detail)));
                break;
            case "signin.ok" or "signin.oidc" when entry.UserId is { } userId:
                await NewDeviceAsync(scan, entry, userId, cancellationToken);
                break;
            case "user.2fa.off":
                await TwoFactorOffAsync(scan, entry, UserIdIn(entry.Detail) ?? entry.UserId, cancellationToken);
                break;
            case "user.2fa.reset":
                await TwoFactorOffAsync(scan, entry, ResetUserId(entry.Detail), cancellationToken);
                break;
            case "gate.proxy" when entry.Detail?.StartsWith("Built-in gate off", StringComparison.Ordinal) == true:
                await GateOffAsync(scan, entry, cancellationToken);
                break;
            case ApiKeyAction:
                ApiKey(scan, entry);
                break;
            case "config.update" when ConfigKeys(entry.Detail).Contains(ConfigUpdate.ApiKeyKey, StringComparer.OrdinalIgnoreCase):
                ApiKey(scan, entry);
                break;
            case "import.organizr":
                scan.Raise(new SecurityAlert(SecurityEvent.ImportRun, "Organizr import run",
                    $"{(entry.Username is null ? "The import command" : Name(entry.Username))} imported data from Organizr. Accounts, groups and " +
                    "settings may have changed: check the Users page and the audit log.",
                    entry.Time, "import", entry.Username));
                break;
        }
    }

    private static void FailedSignIn(ScanContext scan, AuditEntry entry)
    {
        var window = TimeSpan.FromMinutes(Math.Clamp(scan.Settings.FailedSignInMinutes, 1, 24 * 60));
        var threshold = Math.Clamp(scan.Settings.FailedSignInCount, 2, 1000);
        var minutes = ((int)window.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        var ip = IpOf(entry.Detail);
        if (entry.UserId is { } userId && scan.Failures.Add($"account:{userId.ToString(CultureInfo.InvariantCulture)}", entry.Time, window) is var count && count >= threshold)
        {
            scan.Raise(new SecurityAlert(SecurityEvent.FailedSignIns, $"{Count(count)} failed sign-ins for {Name(entry.Username)}",
                $"{Count(count)} failed sign-ins for {Name(entry.Username)} in the last {minutes} minutes, the latest from {AddressWords(ip)}.",
                entry.Time, $"failed-signins:account:{userId.ToString(CultureInfo.InvariantCulture)}", entry.Username, ip));
            // One alert for one account guessed at from one place: the address's count still goes on.
            if (ip is not null)
            {
                scan.Failures.Add($"ip:{ip}", entry.Time, window);
            }

            return;
        }

        if (ip is not null && scan.Failures.Add($"ip:{ip}", entry.Time, window) is var fromIp && fromIp >= threshold)
        {
            scan.Raise(new SecurityAlert(SecurityEvent.FailedSignIns, $"{Count(fromIp)} failed sign-ins from {ip}",
                $"{Count(fromIp)} failed sign-ins from {AddressWords(ip)} in the last {minutes} minutes, for one or more accounts.",
                entry.Time, $"failed-signins:ip:{ip}", Address: ip));
        }
    }

    private static async Task NewDeviceAsync(ScanContext scan, AuditEntry entry, int userId, CancellationToken cancellationToken)
    {
        var user = await scan.Db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Username, u.GroupId }).FirstOrDefaultAsync(cancellationToken);
        if (user?.GroupId != GroupLevels.Admin ||
            await NewDevices.CheckAsync(scan.Db, userId, entry.Time, IpOf(entry.Detail), cancellationToken) is not { } device)
        {
            return;
        }

        scan.Raise(new SecurityAlert(SecurityEvent.NewDevice, $"New sign-in for admin {Name(user.Username)}",
            $"{Name(user.Username)} signed in with a browser and network HomePort hasn't seen for them before: {device.Key}" +
            $"{(device.Address is null ? string.Empty : $" ({device.Address})")}. If that wasn't them, end the session on the Users page and change their password.",
            entry.Time, $"new-device:{userId.ToString(CultureInfo.InvariantCulture)}", user.Username, device.Address));
    }

    private static async Task TwoFactorOffAsync(ScanContext scan, AuditEntry entry, int? userId, CancellationToken cancellationToken)
    {
        if (userId is not { } id)
        {
            return;
        }

        var user = await scan.Db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.Username, u.GroupId }).FirstOrDefaultAsync(cancellationToken);
        if (user?.GroupId != GroupLevels.Admin)
        {
            return;
        }

        var by = entry.UserId == id ? "They turned it off themselves" : $"{(entry.Username is null ? "Someone" : Name(entry.Username))} turned it off";
        scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, $"Two-factor sign-in turned off for admin {Name(user.Username)}",
            $"{by}. {Name(user.Username)} now signs in with a password alone until they set it up again.",
            entry.Time, $"protection-off:2fa:{id.ToString(CultureInfo.InvariantCulture)}", user.Username));
    }

    private static async Task GateOffAsync(ScanContext scan, AuditEntry entry, CancellationToken cancellationToken)
    {
        var previous = await scan.Db.AuditLog.AsNoTracking()
            .Where(a => a.Action == "gate.proxy" && a.Id < entry.Id)
            .OrderByDescending(a => a.Id)
            .Select(a => a.Detail)
            .FirstOrDefaultAsync(cancellationToken);
        if (previous?.StartsWith("Built-in gate on", StringComparison.Ordinal) != true)
        {
            return;
        }

        scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "Built-in gate switched off",
            $"{By(entry)} switched the built-in gate off. The apps it protected are no longer behind HomePort's sign-in.",
            entry.Time, "protection-off:gate", entry.Username));
    }

    private static void ApiKey(ScanContext scan, AuditEntry entry) =>
        scan.Raise(new SecurityAlert(SecurityEvent.ProtectionOff, "API key replaced",
            $"{By(entry)} replaced HomePort's API key. Apps still using the old key stop working; anyone holding the new one acts as an Admin.",
            entry.Time, "protection-off:apikey", entry.Username));

    /// <summary>The TLS weakening of a settings section, found by comparing what was stored before and after.</summary>
    public static SecurityAlert TlsWeakened(string label, DateTime time, string section) =>
        new(SecurityEvent.ProtectionOff, $"{label}: TLS check weakened",
            $"The {label} settings were saved with TLS or its certificate check turned off or loosened. The audit log shows who changed settings around then.",
            time, $"protection-off:tls:{section}");

    /// <summary>An account name for an alert, with anything that looks like a secret masked.</summary>
    public static string Name(string? username) =>
        AuditRedaction.Redact(username) is { Length: > 0 } name ? (name.Length > 100 ? name[..100] : name) : "an unknown account";

    private static string By(AuditEntry entry) => entry.Username is null ? "Someone" : Name(entry.Username);

    private static string Count(int count) => count.ToString(CultureInfo.InvariantCulture);

    private static string AddressWords(string? ip) =>
        ip is null ? "an unknown address" : IPAddress.TryParse(ip, out var address) && IPAddress.IsLoopback(address) ? "this computer" : ip;

    /// <summary>The <c>ip=</c> part of a sign-in entry, when it's an address.</summary>
    internal static string? IpOf(string? detail) =>
        detail is not null && Ip().Match(detail) is { Success: true } match && IPAddress.TryParse(match.Groups[1].Value, out var address)
            ? address.ToString()
            : null;

    // "User 5 'bob' through the API" (AdminAudit.Describe).
    private static int? UserIdIn(string? detail) =>
        detail is not null && DescribedUser().Match(detail) is { Success: true } match &&
        int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    // "two-factor sign-in turned off for user 5" (TwoFactorReset).
    private static int? ResetUserId(string? detail) =>
        detail is not null && ResetUser().Match(detail) is { Success: true } match &&
        int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    // "Config keys: a, b" (ConfigUpdate).
    private static string[] ConfigKeys(string? detail) =>
        detail?.StartsWith("Config keys: ", StringComparison.Ordinal) == true
            ? detail["Config keys: ".Length..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];

    [GeneratedRegex(@"\bip=(\S+)")]
    private static partial Regex Ip();

    [GeneratedRegex(@"^User ([0-9]+) '")]
    private static partial Regex DescribedUser();

    [GeneratedRegex(@"\bfor user ([0-9]+)$")]
    private static partial Regex ResetUser();
}
