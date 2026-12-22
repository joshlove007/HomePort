using System.Collections.Concurrent;
using System.Globalization;
using HomePort.Data;
using HomePort.Web.Admin;

namespace HomePort.Web.AdminApi;

/// <summary>
/// Reads by API tokens, audited without drowning the log: each read is only counted here, and once an hour each token
/// that read anything gets one <c>api.reads</c> entry ("214 reads: overview, tokens"). Writes and refusals are audited
/// one by one where they happen. Counts not yet written are lost on a crash, never on a normal stop.
/// </summary>
internal sealed partial class AdminApiReads(IServiceScopeFactory scopes, TimeProvider time, ILogger<AdminApiReads> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private const int MaxTokens = 1_000;

    private sealed record Who(int TokenId, string TokenName, int OwnerId, string OwnerName);

    private readonly ConcurrentDictionary<Who, ConcurrentDictionary<string, int>> _reads = new();

    /// <summary>Counts a successful read of <paramref name="area"/> (the first path segment after <c>/api/admin/v1</c>).</summary>
    public void Note(AgentAuth.ApiCaller caller, string area)
    {
        if (caller.TokenId is not { } id || (_reads.Count >= MaxTokens && !_reads.Keys.Any(w => w.TokenId == id)))
        {
            return;
        }

        var areas = _reads.GetOrAdd(new Who(id, caller.TokenName ?? string.Empty, caller.UserId, caller.Username), _ => new ConcurrentDictionary<string, int>(StringComparer.Ordinal));
        areas.AddOrUpdate(area, 1, (_, count) => count + 1);
    }

    /// <summary>Writes one <c>api.reads</c> entry per token counted so far.</summary>
    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        var batch = new List<(Who Who, Dictionary<string, int> Areas)>();
        foreach (var who in _reads.Keys)
        {
            if (_reads.TryRemove(who, out var areas))
            {
                batch.Add((who, new Dictionary<string, int>(areas, StringComparer.Ordinal)));
            }
        }

        if (batch.Count == 0)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var (who, areas) in batch)
        {
            var total = areas.Values.Sum();
            db.AuditLog.Add(new AuditEntry
            {
                Time = now,
                UserId = who.OwnerId,
                Username = who.OwnerName,
                Action = "api.reads",
                Detail = string.Create(CultureInfo.InvariantCulture,
                    $"{AdminAudit.Describe("API token", who.TokenId, who.TokenName)}: {total} read(s) of {string.Join(", ", areas.OrderByDescending(a => a.Value).Select(a => a.Key))}"),
                Via = AdminVia.Token(who.TokenId, who.TokenName).Stamp,
            });
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, stoppingToken);
                await FlushAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                var error = exception.GetType().Name;
                LogWriteFailed(logger, error);
            }
        }

        try
        {
            await FlushAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var error = exception.GetType().Name;
            LogWriteFailed(logger, error);
        }
    }

    [LoggerMessage(EventId = 2504, Level = LogLevel.Warning, Message = "Couldn't write the admin API's read counts to the audit log ({Error})")]
    private static partial void LogWriteFailed(ILogger logger, string error);
}
