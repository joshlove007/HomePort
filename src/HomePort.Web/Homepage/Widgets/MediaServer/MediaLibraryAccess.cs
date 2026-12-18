using HomePort.Integrations.MediaServer;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// Which library account the homepage shows (see <see cref="MediaServerWidgetSettings.LibraryUser"/>) and which items
/// that account can see. Now playing, item details and artwork only show items it can see, so a caller allowed one
/// block can't step through ids to items from libraries the account hasn't got. Anything not confirmed visible counts
/// as hidden. Answers are kept briefly per server and account in a size-limited cache; failures aren't kept.
/// </summary>
internal sealed class MediaLibraryAccess : IDisposable
{
    public const int MaxEntries = 4096;

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });

    /// <summary>The account's id: the configured one by name (ignoring case), else the first enabled administrator.</summary>
    public async Task<string> UserIdAsync(MediaSource source, CancellationToken cancellationToken)
    {
        var name = source.Settings.LibraryUser.Trim();
        var key = $"user\n{source.App.Type}\n{source.Connection.ServerKey}\n{name}";
        if (_cache.TryGetValue(key, out string? cached) && cached is not null)
        {
            return cached;
        }

        var users = await source.Client.GetUsersAsync(source.Auth, cancellationToken);
        var id = Choose(users, name)?.Id ?? throw new HttpRequestException($"{source.App.Title} has no account to show the libraries of.");
        Keep(key, id);
        return id;
    }

    /// <summary>The enabled account named <paramref name="name"/> (ignoring case), or the first enabled administrator when it's empty.</summary>
    public static MediaServerUser? Choose(IEnumerable<MediaServerUser?> users, string? name)
    {
        var usable = users.OfType<MediaServerUser>().Where(user => MediaServerClient.IsItemId(user.Id) && user.Policy?.IsDisabled != true).ToList();
        name = name?.Trim() ?? string.Empty;
        return name.Length > 0
            ? usable.FirstOrDefault(user => string.Equals(user.Name, name, StringComparison.OrdinalIgnoreCase))
            : usable.FirstOrDefault(user => user.Policy?.IsAdministrator == true);
    }

    /// <summary>Which of <paramref name="itemIds"/> the account can see; ids beyond one query's worth count as hidden.</summary>
    public async Task<IReadOnlySet<string>> VisibleAsync(MediaSource source, string userId, IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken)
    {
        var prefix = $"item\n{source.App.Type}\n{source.Connection.ServerKey}\n{userId}\n";
        var visible = new HashSet<string>(StringComparer.Ordinal);
        var unknown = new List<string>();
        foreach (var id in itemIds.Where(MediaServerClient.IsItemId).Distinct(StringComparer.Ordinal))
        {
            if (_cache.TryGetValue(prefix + id, out bool shown))
            {
                if (shown)
                {
                    visible.Add(id);
                }
            }
            else if (unknown.Count < MediaServerClient.MaxIdsPerQuery)
            {
                unknown.Add(id);
            }
        }

        if (unknown.Count > 0)
        {
            var found = await source.Client.GetVisibleIdsAsync(source.Auth, userId, unknown, cancellationToken);
            foreach (var id in unknown)
            {
                var shown = found.Contains(id);
                Keep(prefix + id, shown);
                if (shown)
                {
                    visible.Add(id);
                }
            }
        }

        return visible;
    }

    public void Dispose() => _cache.Dispose();

    private void Keep<T>(string key, T value) =>
        _cache.Set(key, value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });
}
