using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Plugins;
using HomePort.Web.Users.Avatars;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>
/// Organizr's checks for its setup wizard and scheduler (docs/spec/api/index.md, "test"): <c>POST</c> and <c>GET
/// /test/cron</c>, <c>POST /test/path</c>, <c>/test/folder</c> and <c>/test/database</c>. HomePort has no wizard: its
/// data folder and database come from <c>HomePort__DataPath</c>, so these only ever look at HomePort's own folder and
/// database, never at a path or a server named in the request, and never say where the folder is.
/// </summary>
internal static class SetupTestCompatEndpoints
{
    public const string CronValid = "Cron schedule is valid";

    public const string CronInvalid = "Cron schedule is not valid";

    public const string CronRunning = "Cron is running";

    public const string CronNotRunning = "Cron is not running";

    public const string FolderWritable = "HomePort's data folder is writable";

    public const string FolderNotWritable = "HomePort's data folder is not writable";

    public const string DatabaseConnected = "Database connection successful";

    public const string DatabaseFailed = "Could not connect to the database";

    public static RouteGroupBuilder MapSetupTestCompat(this RouteGroupBuilder api)
    {
        api.MapPost("/test/cron", ValidateCronAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapGet("/test/cron", Heartbeat).RequireCompatGroup(GroupLevels.CoAdmin);

        // Organizr's wizard route: no sign-in, and off once installed. HomePort counts as installed once it has an account.
        api.MapPost("/test/path", PathAsync).RequireCompatFormKey();

        // Level 1 in Organizr; admins only here, as only they look after the server.
        api.MapPost("/test/folder", Folder).RequireCompatGroup(GroupLevels.Admin).RequireCompatFormKey();
        api.MapPost("/test/database", DatabaseAsync).RequireCompatGroup(GroupLevels.Admin).RequireCompatFormKey();
        return api;
    }

    /// <summary>
    /// Body <c>schedule</c> (or <c>cron</c>): a five-field cron expression as HomePort's schedules take it
    /// (<see cref="CronExpression"/>). 200 with <c>data.next</c>, the next run in the server's time zone; 422 otherwise.
    /// </summary>
    internal static async Task<IResult> ValidateCronAsync(HttpContext http, TimeProvider time, CancellationToken cancellationToken)
    {
        var body = await CompatRequest.ReadAsync(http, cancellationToken);
        var schedule = body.GetValueOrDefault("schedule") is { Length: > 0 } value ? value : body.GetValueOrDefault("cron");
        if (string.IsNullOrWhiteSpace(schedule))
        {
            return OrganizrResponse.Error("schedule was not supplied", StatusCodes.Status422UnprocessableEntity);
        }

        if (!CronExpression.TryParse(schedule, out var cron) || cron.Next(time.GetUtcNow(), time.LocalTimeZone) is not { } next)
        {
            return OrganizrResponse.Error(CronInvalid, StatusCodes.Status422UnprocessableEntity);
        }

        return OrganizrResponse.Success(new { next = TimeZoneInfo.ConvertTime(next, time.LocalTimeZone).ToString("O", System.Globalization.CultureInfo.InvariantCulture) }, CronValid);
    }

    /// <summary>
    /// Whether HomePort's schedulers (<see cref="SchedulerHeartbeat"/>) are going round: 200 when all are, else 500.
    /// <c>data</c> has each one's last round (UTC, null before the first) and whether it counts as running.
    /// </summary>
    internal static IResult Heartbeat(SchedulerHeartbeat heartbeat, TimeProvider time)
    {
        var now = time.GetUtcNow();
        var schedulers = SchedulerHeartbeat.StaleAfter.Keys.ToDictionary(
            name => name,
            name => new { lastRun = heartbeat.Last(name)?.UtcDateTime, running = heartbeat.IsRunning(name, now) },
            StringComparer.Ordinal);
        return schedulers.Values.All(s => s.running)
            ? OrganizrResponse.Success(schedulers, CronRunning)
            : OrganizrResponse.Error(CronNotRunning, StatusCodes.Status500InternalServerError, schedulers);
    }

    /// <summary>Before the first account, HomePort's own data folder (whatever path is sent); after that the route is off.</summary>
    internal static async Task<IResult> PathAsync(HomePortDb db, HomePortOptions options, CancellationToken cancellationToken) =>
        await db.Users.AnyAsync(cancellationToken) ? OrganizrResponse.NotAuthorized() : Folder(options);

    internal static IResult Folder(HomePortOptions options) => IsWritable(options.ResolvedDataPath)
        ? OrganizrResponse.Success(message: FolderWritable)
        : OrganizrResponse.Error(FolderNotWritable, StatusCodes.Status500InternalServerError);

    /// <summary>HomePort's own database; connection details in the request are ignored.</summary>
    internal static async Task<IResult> DatabaseAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        bool connected;
        try
        {
            // A query as well: a file that opens but can't be read (corrupt, locked for long) isn't a working database.
            connected = await db.Database.CanConnectAsync(cancellationToken);
            if (connected)
            {
                await db.Users.AnyAsync(cancellationToken);
            }
        }
        catch (System.Data.Common.DbException)
        {
            connected = false;
        }

        return connected
            ? OrganizrResponse.Success(message: DatabaseConnected)
            : OrganizrResponse.Error(DatabaseFailed, StatusCodes.Status500InternalServerError);
    }

    /// <summary>Creates and deletes a file of HomePort's own naming in <paramref name="folder"/>.</summary>
    internal static bool IsWritable(string folder)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(folder, $".write-test-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
