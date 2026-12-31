using System.Collections.Concurrent;
using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// What every frame check goes through, from the endpoint and from the tab editor alike: at most
/// <see cref="ChecksPerMinute"/> per person in any minute, then the check (<see cref="FrameCheck"/>), then an audit
/// entry naming the caller, the host and port (never the path or query, which can carry tokens) and the verdict.
/// </summary>
internal sealed class FrameCheckGate(TimeProvider time)
{
    public const int ChecksPerMinute = 6;

    public const string LimitMessage = "That's a lot of checks in a short time. Try again in a minute.";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<int, Queue<DateTime>> _recent = new();

    /// <summary>
    /// Checks <paramref name="rawUrl"/> (a tab address, variables and all) as the calling admin's portal would open it.
    /// Null when the caller already used up this minute's checks; <see cref="Unfillable"/>, without contacting
    /// anything, when it uses a variable that has no value for them here. <paramref name="via"/> marks the audit entry of
    /// a check made through the admin API.
    /// </summary>
    public static async Task<FrameCheckResult?> RunAsync(
        IServiceProvider services, CurrentUser caller, string? rawUrl, Uri portal, string? komga, CancellationToken cancellationToken, string? via = null)
    {
        var db = services.GetRequiredService<HomePortDb>();
        if (await ExpandAsync(db, caller, rawUrl, portal.Authority, komga, cancellationToken) is not (true, var url))
        {
            return Unfillable;
        }

        if (!services.GetRequiredService<FrameCheckGate>().TryStart(caller.Id ?? 0))
        {
            return null;
        }

        var result = await services.GetRequiredService<FrameCheck>().CheckAsync(url, portal, cancellationToken);
        var target = FrameCheck.IsCheckableUrl(url, out var uri)
            ? $"{uri.HostName()}:{uri.Port.ToString(CultureInfo.InvariantCulture)}"
            : "an address that isn't http(s)";
        AdminAudit.Add(db, caller, services.GetRequiredService<TimeProvider>(), "tab.framecheck",
            $"Frame check of {target}: {result.Verdict.ToString().ToLowerInvariant()}", via);
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// For the tab editor: <see cref="RunAsync"/> for <paramref name="rawUrl"/>, or null when the editor's address
    /// (<paramref name="currentAddress"/>) changed while it ran, since the answer then belongs to an address that's gone.
    /// </summary>
    public static async Task<FrameCheckResult?> CheckEditorAddressAsync(
        IServiceProvider services, CurrentUser caller, string? rawUrl, Uri portal, Func<string?> currentAddress, CancellationToken cancellationToken)
    {
        var result = await RunAsync(services, caller, rawUrl, portal, komga: null, cancellationToken) ?? new FrameCheckResult(FrameVerdict.Unknown, LimitMessage);
        return currentAddress() == rawUrl ? result : null;
    }

    internal static FrameCheckResult Unfillable { get; } = new(FrameVerdict.Unknown,
        "This address uses a variable (such as {email} or {komga}) that has no value for you here, so HomePort didn't check it.") { InvalidAddress = true };

    /// <summary>
    /// The address with the URL variables filled in for <paramref name="caller"/>, from the same values the portal uses
    /// (their user row and group name); not filled when a variable it uses has no value. <paramref name="komga"/> is the
    /// caller's Komga cookie, when there's a request to read it from.
    /// </summary>
    internal static async Task<(bool Filled, string? Url)> ExpandAsync(
        HomePortDb db, CurrentUser caller, string? url, string domain, string? komga, CancellationToken cancellationToken)
    {
        if (url is null || !url.Contains('{', StringComparison.Ordinal))
        {
            return (true, url);
        }

        var user = caller.Id is { } id ? await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancellationToken) : null;
        var groupName = await db.Groups.AsNoTracking().Where(g => g.Id == caller.GroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken);
        var values = new TabUrlContext(domain, user?.Username ?? caller.Username ?? string.Empty, user?.Email ?? string.Empty,
            groupName ?? string.Empty, caller.GroupId, komga ?? string.Empty);
        (string Variable, string Value)[] variables =
        [
            ("{domain}", values.Domain), ("{username}", values.Username), ("{username_lower}", values.Username),
            ("{email}", values.Email), ("{group}", values.GroupName), ("{komga}", values.Komga),
        ];
        return variables.Any(v => v.Value.Length == 0 && url.Contains(v.Variable, StringComparison.Ordinal))
            ? (false, null)
            : (true, TabUrls.Substitute(url, values));
    }

    /// <summary>Counts a check for <paramref name="userId"/>; false when they already had their share this minute.</summary>
    internal bool TryStart(int userId)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var recent = _recent.GetOrAdd(userId, _ => new Queue<DateTime>());
        lock (recent)
        {
            while (recent.TryPeek(out var oldest) && now - oldest >= Window)
            {
                recent.Dequeue();
            }

            if (recent.Count >= ChecksPerMinute)
            {
                return false;
            }

            recent.Enqueue(now);
            return true;
        }
    }
}
