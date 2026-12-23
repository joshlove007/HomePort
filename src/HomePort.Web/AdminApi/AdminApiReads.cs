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

    private sealed record Who(int TokenId, string TokenName, int OwnerId, string OwnerName, string Kind);

    // Counting and taking a batch hold the same lock, so every read lands in exactly one batch.
    private readonly Dictionary<Who, Dictionary<string, int>> _reads = [];
    private readonly Lock _lock = new();

    /// <summary>Counts a successful read of <paramref name="area"/> (the first path segment after <c>/api/admin/v1</c>).</summary>
    public void Note(AgentAuth.ApiCaller caller, string area, string kind = AdminVia.Api)
    {
        if (caller.TokenId is not { } id)
        {
            return;
        }

        Add(new Who(id, caller.TokenName ?? string.Empty, caller.UserId, caller.Username, kind), area, 1);
    }

    private void Add(Who who, string area, int count)
    {
        lock (_lock)
        {
            if (!_reads.TryGetValue(who, out var areas))
            {
                if (_reads.Count >= MaxTokens)
                {
                    return;
                }

                _reads[who] = areas = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            areas[area] = areas.GetValueOrDefault(area) + count;
        }
    }

    /// <summary>Writes one <c>api.reads</c> entry per token counted so far.</summary>
    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        List<(Who Who, Dictionary<string, int> Areas)> batch;
        lock (_lock)
        {
            batch = [.. _reads.Select(pair => (pair.Key, pair.Value))];
            _reads.Clear();
        }

        if (batch.Count == 0)
        {
            return;
        }

        try
        {
            await WriteAsync(batch, cancellationToken);
        }
        catch
        {
            // Counted again for the next round (or the final flush), never lost to one failed write.
            foreach (var (who, areas) in batch)
            {
                foreach (var (area, count) in areas)
                {
                    Add(who, area, count);
                }
            }

            throw;
        }
    }

    private async Task WriteAsync(List<(Who Who, Dictionary<string, int> Areas)> batch, CancellationToken cancellationToken)
    {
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
                Via = AdminVia.Token(who.TokenId, who.TokenName, who.Kind).Stamp,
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
