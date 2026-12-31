namespace HomePort.Web.Hosting;

/// <summary>
/// Requests nobody waits for any more: someone clicked on, or closed the tab, before the page had loaded. Blazor goes on to
/// render a page whose loading was cancelled, which then fails on whatever is missing. Such a failure says nothing about
/// HomePort, so it doesn't belong in the log as an error; passed on as a cancellation, ASP.NET Core only notes it at Debug.
/// Failures of requests someone still waits for aren't touched.
/// </summary>
internal static partial class CancelledRequests
{
    /// <summary>Goes right inside the error page, so everything after it is covered.</summary>
    public static void UseCancelledRequests(this WebApplication app) => app.Use(async (http, next) =>
    {
        try
        {
            await next(http);
        }
        catch (Exception exception) when (exception is not OperationCanceledException && http.RequestAborted.IsCancellationRequested)
        {
            LogFailed(app.Logger, exception);
            throw new OperationCanceledException("The request was cancelled.", exception, http.RequestAborted);
        }
    });

    [LoggerMessage(LogLevel.Debug, "A request that was cancelled failed afterwards")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
