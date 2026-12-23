using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Data;

/// <summary>
/// A number that changes whenever an account or session changes in a way that can end or narrow someone's access:
/// sign-out, revoked sessions, a lock, disable, delete, group or security-stamp change. In-memory caches of access
/// decisions (forward auth) ignore anything they read under an older number, so such changes apply at once.
/// Tracked changes to users and sessions are noticed by <see cref="Interceptor"/> (once when saved, again when their
/// transaction commits); code that changes them with <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> calls
/// <see cref="HomePortDb.AccessChanged"/>.
/// The number only lives in this process. The admin and import commands run as separate processes beside the web app,
/// so they also <see cref="PublishAsync">publish</see> a new random stamp in the <see cref="SharedSection"/> settings
/// row once their change is committed; forward auth's cache notices it on its next decision (it reads the row again
/// whenever SQLite's <c>data_version</c> says another connection committed something).
/// </summary>
public static class AccessGeneration
{
    /// <summary>The <see cref="HomePortDb.Settings"/> row other processes change to tell the web app that access changed.</summary>
    public const string SharedSection = "accessGeneration";

    private static long _value;

    public static long Current => Interlocked.Read(ref _value);

    internal static void Bump() => Interlocked.Increment(ref _value);

    /// <summary>The stamp other processes published last, or null when none ever did.</summary>
    public static Task<string?> ReadSharedAsync(HomePortDb db, CancellationToken cancellationToken) =>
        db.Settings.AsNoTracking().Where(s => s.Name == SharedSection).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// For a process beside the web app (the admin and import commands): when access changed here since
    /// <paramref name="since"/> (an earlier <see cref="Current"/>), publishes a new shared stamp. Call once the change
    /// is committed, so the web app can't cache what it reads in between under the new stamp.
    /// </summary>
    public static async Task PublishAsync(IServiceProvider services, long since, CancellationToken cancellationToken)
    {
        if (Current == since)
        {
            return;
        }

        await using var scope = services.CreateAsyncScope();
        await WriteSharedAsync(
            scope.ServiceProvider.GetRequiredService<HomePortDb>(), scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, cancellationToken);
    }

    internal static async Task WriteSharedAsync(HomePortDb db, DateTime now, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new { stamp = Guid.NewGuid().ToString("N") });
        // One statement, so two commands finishing together can't both try to add the row.
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO Settings (Name, Json, Updated) VALUES ({SharedSection}, {json}, {now}) ON CONFLICT(Name) DO UPDATE SET Json = excluded.Json, Updated = excluded.Updated",
            cancellationToken);
    }

    internal sealed class Interceptor : ISaveChangesInterceptor, IDbTransactionInterceptor
    {
        public static Interceptor Instance { get; } = new();

        public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Notice(eventData.Context);
            return result;
        }

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Notice(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
        {
            Saved(eventData.Context);
            return result;
        }

        public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Saved(eventData.Context);
            return ValueTask.FromResult(result);
        }

        public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Committed(eventData);

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Committed(eventData);
            return Task.CompletedTask;
        }

        public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Forget(eventData);

        public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Forget(eventData);
            return Task.CompletedTask;
        }

        private static void Notice(DbContext? context)
        {
            if (context is HomePortDb db && context.ChangeTracker.Entries().Any(entry =>
                    entry.Entity is User or Session && entry.State is EntityState.Modified or EntityState.Deleted))
            {
                db.AccessChangePending = true;
            }
        }

        private static void Saved(DbContext? context)
        {
            if (context is HomePortDb { AccessChangePending: true } db)
            {
                Bump();
                // Inside a transaction, bump again on commit: a cache filled meanwhile still read the old rows.
                db.AccessChangePending = db.Database.CurrentTransaction is not null;
            }
        }

        private static void Committed(TransactionEndEventData eventData)
        {
            if (eventData.Context is not HomePortDb db)
            {
                return;
            }

            if (db.AccessChangePending)
            {
                Bump();
                db.AccessChangePending = false;
            }

            db.TransactionEnded(eventData.TransactionId, committed: true);
        }

        private static void Forget(TransactionEndEventData eventData)
        {
            if (eventData.Context is HomePortDb db)
            {
                db.AccessChangePending = false;
                db.TransactionEnded(eventData.TransactionId, committed: false);
            }
        }
    }
}
