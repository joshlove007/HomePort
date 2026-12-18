using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins.Speedtest;

/// <summary>A finished test as the browser reports it.</summary>
internal sealed record SpeedtestRun(double DownloadMbps, double UploadMbps, double PingMs, double JitterMs)
{
    // Generous upper bounds: a value past these is a broken or made-up report, not a fast link.
    private const double MaxMbps = 1_000_000;
    private const double MaxMs = 60_000;

    public bool IsValid =>
        InRange(DownloadMbps, MaxMbps) && InRange(UploadMbps, MaxMbps) && InRange(PingMs, MaxMs) && InRange(JitterMs, MaxMs);

    private static bool InRange(double value, double max) => double.IsFinite(value) && value >= 0 && value <= max;
}

/// <summary>A stored result as the caller's own history shows it.</summary>
internal sealed record SpeedtestHistoryRow(long Id, DateTime Time, double DownloadMbps, double UploadMbps, double PingMs, double JitterMs)
{
    public static SpeedtestHistoryRow From(SpeedtestResult result) =>
        new(result.Id, result.Time, result.DownloadMbps, result.UploadMbps, result.PingMs, result.JitterMs);
}

/// <summary>Stored results. Each user keeps their newest <see cref="KeepPerUser"/>, so a busy tester can't fill the database.</summary>
internal static class SpeedtestHistory
{
    public const int KeepPerUser = 50;

    public static async Task<List<SpeedtestHistoryRow>> ForUserAsync(HomePortDb db, int userId, int take, CancellationToken cancellationToken) =>
        (await db.SpeedtestResults.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.Id)
            .Take(take)
            .ToListAsync(cancellationToken))
        .ConvertAll(SpeedtestHistoryRow.From);

    /// <summary>
    /// Saves <paramref name="result"/> and drops that user's results beyond the newest <see cref="KeepPerUser"/>, as one
    /// serialized transaction (see <see cref="AdminWrite"/>): overlapping saves for one user wait for each other instead
    /// of pruning the same rows, and a failed prune rolls the insert back. The caller's session is checked again inside
    /// that transaction (still active and still <paramref name="result"/>'s user), because an import or an admin can
    /// replace or remove the account while the request is running; false, and nothing saved, when it no longer is.
    /// </summary>
    public static async Task<bool> AddAsync(HomePortDb db, SpeedtestResult result, string sessionId, DateTime now, CancellationToken cancellationToken) =>
        await AdminWrite.RunAsync(db, async () =>
        {
            if (await Sessions.FindActiveAsync(db, sessionId, now, cancellationToken) is not { } session || session.UserId != result.UserId)
            {
                return AdminError.NotAuthorized;
            }

            result.Username = session.Username;
            db.SpeedtestResults.Add(result);
            await db.SaveChangesAsync(cancellationToken);

            var old = await db.SpeedtestResults
                .Where(r => r.UserId == result.UserId)
                .OrderByDescending(r => r.Id)
                .Skip(KeepPerUser)
                .ToListAsync(cancellationToken);
            if (old.Count > 0)
            {
                db.SpeedtestResults.RemoveRange(old);
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }, cancellationToken) is null;

    public static double Round(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
