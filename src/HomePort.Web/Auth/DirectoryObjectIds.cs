using HomePort.Data;
using HomePort.Web.Users.Identity;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth;

/// <summary>
/// Keeps <see cref="User.DirectoryObjectId"/>: the directory entry's own id (<c>objectGUID</c> or <c>entryUUID</c>).
/// A directory sign-in reads it as the person; a linked-account refresh may fill a missing id with the lookup account.
/// It identifies the entry through renames and moves, for linking it with certainty later.
/// </summary>
internal static partial class DirectoryObjectIds
{
    /// <summary>
    /// Fills a missing id for a linked account from a lookup. Unlike a sign-in, a lookup must never replace an existing
    /// id or take one another account already owns. A concurrent sign-in or refresh wins if it fills it first.
    /// </summary>
    public static async Task<bool> BackfillAsync(IServiceScopeFactory scopes, int userId, IdentityLink link, Guid? objectId, ILogger logger, CancellationToken cancellationToken)
    {
        if (objectId is not { } id || id == Guid.Empty)
        {
            return false;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
            if (!await db.ExternalLogins.AnyAsync(l => l.UserId == userId && l.Provider == link.Provider && l.Issuer == link.Issuer && l.Subject == link.Subject, cancellationToken))
            {
                LogBackfillLinkChanged(logger, userId);
                return false;
            }
            if (await db.Users.AnyAsync(u => u.Id != userId && u.DirectoryObjectId == id, cancellationToken))
            {
                LogBackfillTaken(logger, userId);
                return false;
            }

            var changed = await db.Users.Where(u => u.Id == userId && !u.Disabled && u.DirectoryObjectId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryObjectId, id), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return changed > 0;
        }
        catch (Exception exception) when (exception is DbUpdateException or System.Data.Common.DbException)
        {
            LogFailed(logger, exception, userId);
            return false;
        }
    }

    /// <summary>
    /// Stores <paramref name="objectId"/> on the account that just signed in with it, in a scope of its own, only while its
    /// security stamp is still <paramref name="expectedStamp"/> (the one the sign-in checked the password under): a password
    /// reset or "sign out everywhere" committed meanwhile wins, and nothing is changed. Never takes an id another account
    /// already has. Failures are logged and never affect the sign-in.
    /// </summary>
    public static async Task RecordAsync(IServiceScopeFactory scopes, int userId, string expectedStamp, Guid? objectId, ILogger logger, CancellationToken cancellationToken)
    {
        if (objectId is not { } id)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            // One write lock from the ownership check to the change, so two sign-ins can't both take the same id.
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
            if (await db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefaultAsync(cancellationToken) != expectedStamp)
            {
                LogStale(logger, userId);
                return;
            }

            if (await db.Users.AnyAsync(u => u.Id != userId && u.DirectoryObjectId == id, cancellationToken))
            {
                // Whatever id this account had is no longer the entry it signs in as, so it mustn't keep it either.
                await db.Users.Where(u => u.Id == userId && u.DirectoryObjectId != null)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryObjectId, (Guid?)null), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                LogTaken(logger, userId);
                return;
            }

            var previous = await db.Users.Where(u => u.Id == userId).Select(u => u.DirectoryObjectId).FirstOrDefaultAsync(cancellationToken);
            if (previous == id)
            {
                return;
            }

            if (previous is not null)
            {
                LogChanged(logger, userId);
            }

            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryObjectId, id), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        // ExecuteUpdate throws the provider's own exception (a unique index lost to a concurrent sign-in), not DbUpdateException.
        catch (Exception exception) when (exception is DbUpdateException or System.Data.Common.DbException)
        {
            LogFailed(logger, exception, userId);
        }
    }

    [LoggerMessage(EventId = 430, Level = LogLevel.Warning, Message = "Directory: the entry user {UserId} signed in as has an id another HomePort account already has; it isn't stored for this one, and any id it had is cleared")]
    private static partial void LogTaken(ILogger logger, int userId);

    [LoggerMessage(EventId = 431, Level = LogLevel.Warning, Message = "Directory: user {UserId} now signs in as a different directory entry (its objectGUID or entryUUID changed); the new id is stored")]
    private static partial void LogChanged(ILogger logger, int userId);

    [LoggerMessage(EventId = 433, Level = LogLevel.Information, Message = "Directory: user {UserId}'s account changed while they signed in (a password reset or sign-out everywhere); the directory entry's id isn't stored this time")]
    private static partial void LogStale(ILogger logger, int userId);

    [LoggerMessage(EventId = 432, Level = LogLevel.Warning, Message = "Directory: couldn't store the directory entry's id for user {UserId}")]
    private static partial void LogFailed(ILogger logger, Exception exception, int userId);

    [LoggerMessage(EventId = 434, Level = LogLevel.Warning, Message = "Directory: an entry's id already belongs to another HomePort account; it isn't stored for user {UserId}")]
    private static partial void LogBackfillTaken(ILogger logger, int userId);

    [LoggerMessage(EventId = 435, Level = LogLevel.Information, Message = "Directory: the link for user {UserId} changed during the lookup; its entry id isn't stored")]
    private static partial void LogBackfillLinkChanged(ILogger logger, int userId);
}
