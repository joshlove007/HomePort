namespace HomePort.Web.Homepage.Widgets.Tautulli;

/// <summary>
/// Tautulli's friendly names for the Plex card's now playing (Plex's <c>useCustomStreamNames</c> setting): the Plex user
/// name to the name given in Tautulli. Uses the Tautulli connection whether or not the Tautulli card is on, and the
/// feed's shared cache, so Plex never waits on Tautulli for long.
/// </summary>
internal static class TautulliNames
{
    /// <summary>How long a Plex request waits for names before it shows Plex's own (the fetch goes on and is cached).</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(3);

    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The names, or an empty map when Tautulli isn't set up or couldn't say (names then stay as Plex has them).</summary>
    public static async Task<IReadOnlyDictionary<string, string>> ForPlexAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(MaxWait);
        try
        {
            return await TautulliConnection.OpenSavedAsync(services, wait.Token) is { } connection
                ? await services.GetRequiredService<TautulliFeed>().GetNamesAsync(services, connection, wait.Token) ?? None
                : None;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return None;
        }
    }

    /// <summary>The friendly name for a Plex user name, or the name itself.</summary>
    public static string Apply(IReadOnlyDictionary<string, string>? names, string name) =>
        names is not null && names.TryGetValue(name, out var friendly) ? friendly : name;
}
