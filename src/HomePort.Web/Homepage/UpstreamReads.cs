namespace HomePort.Web.Homepage;

/// <summary>
/// Whether a widget's data load got an answer from its app, so widget health only counts a load as good when the
/// widget really read something: a parent card that only holds separately loaded regions, or skips its read because
/// a block is off, counts as neither. The homepage routes put an <see cref="UpstreamFlag"/> on the request before
/// calling the widget (<see cref="Watch"/>); the handler every factory client gets only sets that flag. It never
/// writes to the request's items, which widgets' parallel calls would otherwise change at the same time, and does
/// nothing for any other request (sign-in, pictures, admin pages).
/// </summary>
internal static class UpstreamReads
{
    private static readonly object Key = new();

    /// <summary>Starts watching <paramref name="http"/> for answers from another app. Call it before the widget runs.</summary>
    public static UpstreamFlag Watch(HttpContext http)
    {
        var flag = new UpstreamFlag();
        http.Items[Key] = flag;
        return flag;
    }

    /// <summary>The handler every factory client gets (HomepageSetup).</summary>
    internal sealed class Mark(IHttpContextAccessor accessor) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            // Only reads Items (set before the widget started), so parallel answers can't collide.
            if (accessor.HttpContext?.Items.TryGetValue(Key, out var value) == true && value is UpstreamFlag flag)
            {
                flag.Seen = true;
            }

            return response;
        }
    }
}

/// <summary>Set once any answer from another app arrived during a watched widget load.</summary>
internal sealed class UpstreamFlag
{
    public volatile bool Seen;
}
