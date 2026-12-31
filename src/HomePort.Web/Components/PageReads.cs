namespace HomePort.Web.Components;

/// <summary>
/// Blazor starts components that sit next to each other at the same time, but they share the request's database context,
/// which does one thing at a time. The portal page's views (homepage, bookmarks, speed test)
/// and the homepage's widgets load through this, in turn.
/// </summary>
internal static class PageReads
{
    private static readonly object Key = new();

    public static async Task InTurnAsync(HttpContext http, Func<Task> load)
    {
        // A page renders on one thread at a time, so nobody else adds one in between.
        if (http.Items[Key] is not SemaphoreSlim turn)
        {
            turn = new SemaphoreSlim(1, 1);
            http.Items[Key] = turn;
            http.Response.RegisterForDispose(turn);
        }

        await turn.WaitAsync(http.RequestAborted);
        try
        {
            await load();
        }
        finally
        {
            turn.Release();
        }
    }
}
