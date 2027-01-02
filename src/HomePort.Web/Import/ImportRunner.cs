using HomePort.Data;
using HomePort.Import;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Components.Admin;
using HomePort.Web.Settings;

namespace HomePort.Web.Import;

/// <summary>
/// Runs one import (dry or not) in its own scope for the wizard and the command, turning failures into a message for
/// the admin. An <see cref="ImportException"/> explains itself; anything else gets a fixed message, since its text could
/// hold paths or data, and is logged. Nothing is written either way: the import's transaction rolls back.
/// </summary>
internal static partial class ImportRunner
{
    public const string UnexpectedError = "The import stopped because of an unexpected error, and nothing was written.";

    /// <returns>The report, and what went wrong. Both when the import stopped over something the Admin has to agree to.</returns>
    public static async Task<(ImportReport? Report, string? Error)> RunAsync(
        IServiceScopeFactory scopes, bool apply, string databasePath, string configPath, string dataPath, ImportOptions options, CancellationToken cancellationToken = default)
    {
        // A fresh scope (and database context) per run.
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            if (await RefusedAsync(scope.ServiceProvider, cancellationToken) is { } refused)
            {
                return (null, refused);
            }

            var importer = Create(scope.ServiceProvider);
            var report = apply
                ? await importer.ApplyAsync(databasePath, configPath, dataPath, options, cancellationToken)
                : await importer.DryRunAsync(databasePath, configPath, dataPath, options, cancellationToken);
            return (report, null);
        }
        catch (ImportException exception)
        {
            return (exception.Report, exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFailed(scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ImportRunner)), exception);
            return (null, UnexpectedError);
        }
    }

    /// <summary>
    /// The wizard's import, for an Admin who confirms it's them: it brings accounts and sign-in settings. Refused before
    /// anything runs. One that stopped over something to agree to leaves a remembered confirmation for the next try.
    /// </summary>
    public static async Task<(ImportReport? Report, string? Error, AdminError? Refused)> ApplyAsync(
        IServiceScopeFactory scopes, CurrentUser caller, TimeProvider time, string? code,
        string databasePath, string configPath, string dataPath, ImportOptions options, CancellationToken cancellationToken = default)
    {
        var refused = await AdminPage.RunAsCallerAsync(scopes, caller, time, (services, current) => current.GroupId != GroupLevels.Admin
            ? Task.FromResult<AdminError?>(new AdminError(StatusCodes.Status403Forbidden, "Only admins can do that."))
            : SignInProof.RequireAndKeepAsync(AdminCall.ForPage(services, current), ConfirmGroup.Backups, code, "import-code", cancellationToken));
        if (refused is not null)
        {
            return (null, null, refused);
        }

        var (report, error) = await RunAsync(scopes, apply: true, databasePath, configPath, dataPath, options, cancellationToken);
        if (report?.Applied == true)
        {
            await using var scope = scopes.CreateAsyncScope();
            SignInProof.UsedUp(scope.ServiceProvider, caller);
        }

        return (report, error, null);
    }

    /// <summary>The importer, with the credential binding rule it needs to skip secrets (<see cref="CredentialBindings.KeepForImport"/>).</summary>
    internal static OrganizrImport Create(IServiceProvider services)
    {
        var importer = ActivatorUtilities.CreateInstance<OrganizrImport>(services, (KeepCredentialAddresses)CredentialBindings.KeepForImport,
            (ForgetProviderTrust)Auth.Oidc.OidcAdminRights.ForgetForImport,
            (HoldBackMappings)((options, token) => Auth.Oidc.OidcAdminActions.HoldForImportAsync(services, options, token)),
            (ServerAddresses)CredentialBindings.ServerAddressesForImport, (SecretAddresses)CredentialBindings.SecretAddressesForImport,
            (CanReadSettings)Backups.SettingsCheck.CanBeRead);
        // Turning SHIP's users on takes the import's lock as well, so asked again here the answer holds until the import is done.
        importer.Refused = token => RefusedAsync(services, token);
        return importer;
    }

    private static async Task<string?> RefusedAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        await Auth.ShipDirectory.ShipMode.IsOnAsync(services.GetRequiredService<HomePortDb>(), cancellationToken) ? Auth.ShipDirectory.ShipMode.NoImport : null;

    /// <summary>
    /// Whether <paramref name="caller"/> may still import: their session is active and they're in the Admin group now,
    /// not just when the page opened. The wizard checks before taking uploads and before every run.
    /// </summary>
    public static async Task<bool> CallerMayImportAsync(IServiceScopeFactory scopes, CurrentUser caller, DateTime now, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        return await AdminPage.ResolveCallerAsync(db, caller, now, cancellationToken) is { GroupId: GroupLevels.Admin };
    }

    [LoggerMessage(EventId = 600, Level = LogLevel.Error, Message = "The Organizr import failed unexpectedly; nothing was written")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
