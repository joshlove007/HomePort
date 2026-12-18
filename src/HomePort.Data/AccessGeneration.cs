using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace HomePort.Data;

/// <summary>
/// A number that changes whenever an account or session changes in a way that can end or narrow someone's access:
/// sign-out, revoked sessions, a lock, disable, delete, group or security-stamp change. In-memory caches of access
/// decisions (forward auth) ignore anything they read under an older number, so such changes apply at once.
/// Tracked changes to users and sessions are noticed by <see cref="Interceptor"/> (once when saved, again when their
/// transaction commits); code that changes them with <c>ExecuteUpdate</c>/<c>ExecuteDelete</c> calls
/// <see cref="HomePortDb.AccessChanged"/>.
/// </summary>
public static class AccessGeneration
{
    private static long _value;

    public static long Current => Interlocked.Read(ref _value);

    internal static void Bump() => Interlocked.Increment(ref _value);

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

        public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) => Committed(eventData.Context);

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Committed(eventData.Context);
            return Task.CompletedTask;
        }

        public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Forget(eventData.Context);

        public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Forget(eventData.Context);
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

        private static void Committed(DbContext? context)
        {
            if (context is HomePortDb { AccessChangePending: true } db)
            {
                Bump();
                db.AccessChangePending = false;
            }
        }

        private static void Forget(DbContext? context)
        {
            if (context is HomePortDb db)
            {
                db.AccessChangePending = false;
            }
        }
    }
}
