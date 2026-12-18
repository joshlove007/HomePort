namespace HomePort.Web.Users;

/// <summary>
/// Which user a page about one user (by the id in its address) has loaded. Blazor reuses the page when only the id
/// changes, even while a load is still running, so loads can finish out of order: only the one for the user the address
/// names now is shown, and a user is loaded again whenever it isn't shown and no load for it is running.
/// </summary>
internal sealed class UserPageLoads
{
    private readonly List<int> _running = [];

    /// <summary>The user whose data the page holds, or null before the first load finished.</summary>
    public int? LoadedFor { get; private set; }

    public bool NeedsLoad(int userId) => LoadedFor != userId && !_running.Contains(userId);

    public void Started(int userId) => _running.Add(userId);

    /// <summary>Call when a load ended (also when it failed).</summary>
    public void Ended(int userId) => _running.Remove(userId);

    /// <summary>Whether the data loaded for <paramref name="userId"/> is shown: only while the address still names that user.</summary>
    public bool Accept(int userId, int addressUserId)
    {
        if (userId != addressUserId)
        {
            return false;
        }

        LoadedFor = userId;
        return true;
    }
}
