namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Where sign-ins in progress go back to when the address is too long for their cookie (<see cref="OidcPending.LongestReturnUrl"/>),
/// by state. Only the newest few hundred: anyone can start a sign-in, and one whose address is gone (or that a restart
/// interrupted) still works and ends on the homepage.
/// </summary>
internal sealed class OidcReturnUrls(int capacity = 500)
{
    /// <summary>Longer ones aren't kept at all.</summary>
    public const int Longest = 4000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _urls = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public void Keep(string state, string url)
    {
        if (url.Length > Longest)
        {
            return;
        }

        lock (_lock)
        {
            if (_urls.TryAdd(state, url))
            {
                _order.Enqueue(state);
            }

            if (_order.Count > capacity)
            {
                _urls.Remove(_order.Dequeue());
            }
        }
    }

    public string? Find(string state)
    {
        lock (_lock)
        {
            return _urls.GetValueOrDefault(state);
        }
    }
}
