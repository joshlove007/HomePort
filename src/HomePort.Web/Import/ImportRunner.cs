using HomePort.Import;

namespace HomePort.Web.Import;

/// <summary>
/// Runs one import (dry or not) in its own scope for the wizard and the command, turning failures into a message for
/// the admin. An <see cref="ImportException"/> explains itself; anything else gets a fixed message, since its text could
/// hold paths or data, and is logged. Nothing is written either way: the import's transaction rolls back.
/// </summary>
internal static partial class ImportRunner
{
    public const string UnexpectedError = "The import stopped because of an unexpected error, and nothing was written.";

    public static async Task<(ImportReport? Report, string? Error)> RunAsync(
        IServiceScopeFactory scopes, bool apply, string databasePath, string configPath, string dataPath, ImportOptions options, CancellationToken cancellationToken = default)
    {
        // A fresh scope (and database context) per run.
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(scope.ServiceProvider);
            var report = apply
                ? await importer.ApplyAsync(databasePath, configPath, dataPath, options, cancellationToken)
                : await importer.DryRunAsync(databasePath, configPath, dataPath, options, cancellationToken);
            return (report, null);
        }
        catch (ImportException exception)
        {
            return (null, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ImportRunner)), exception);
            return (null, UnexpectedError);
        }
    }

    [LoggerMessage(EventId = 600, Level = LogLevel.Error, Message = "The Organizr import failed unexpectedly; nothing was written")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
