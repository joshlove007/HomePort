using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Data;

/// <summary>
/// Where <see cref="AccessGeneration"/> leaves word for other processes: a random stamp in the <see cref="SharedSection"/>
/// settings row. The admin and import commands run beside the web app, so they publish a new one once their change is
/// committed; forward auth's cache notices it on its next decision (it reads the row again whenever SQLite's
/// <c>data_version</c> says another connection committed something).
/// </summary>
public sealed class SharedAccessStamp(IServiceScopeFactory scopes, TimeProvider time) : IAccessGenerationStore
{
    /// <summary>The <see cref="HomePortDb.Settings"/> row that holds the stamp.</summary>
    public const string SharedSection = "accessGeneration";

    /// <summary>The stamp other processes published last, or null when none ever did.</summary>
    public static Task<string?> ReadSharedAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Settings.AsNoTracking().Where(s => s.Name == SharedSection).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<string?> ReadSharedAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await ReadSharedAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), cancellationToken);
    }

    /// <inheritdoc />
    public async Task WriteSharedAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await WriteSharedAsync(scope.ServiceProvider.GetRequiredService<HomePortDb>(), time.GetUtcNow().UtcDateTime, cancellationToken);
    }

    internal static async Task WriteSharedAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new { stamp = Guid.NewGuid().ToString("N") });
        // One statement, so two commands finishing together can't both try to add the row.
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO Settings (Name, Json, Updated) VALUES ({SharedSection}, {json}, {now}) ON CONFLICT(Name) DO UPDATE SET Json = excluded.Json, Updated = excluded.Updated",
            cancellationToken);
    }
}
