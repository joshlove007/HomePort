using HomePort.Integrations.MediaServer;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Homepage.Widgets.MediaServer;

/// <summary>
/// Which library account the homepage shows (see <see cref="MediaServerWidgetSettings.LibraryUser"/>) and which items
/// that account can see. Now playing, item details and artwork only show items it can see, so a caller allowed one
/// block can't step through ids to items from libraries the account hasn't got. An item counts as visible only when one
/// of its ancestors (as the account sees them) is one of the libraries the account can open (grouped ones included) and
/// a query as the account rooted in that library finds it, which applies the account's parental rating and blocked
/// tags; anything else, unknown included, counts as hidden. Answers are kept briefly per server and account in a
/// size-limited cache; failures aren't kept.
/// </summary>
internal sealed class MediaLibraryAccess : IDisposable
{
    public const int MaxEntries = 4096;

    /// <summary>Most items checked for one call; more count as hidden.</summary>
    public const int MaxChecked = 100;

    /// <summary>How many items are looked up at the same time.</summary>
    private const int Parallel = 8;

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

    /// <summary>Which of <paramref name="itemIds"/> the account can see; ids beyond <see cref="MaxChecked"/> count as hidden.</summary>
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
            else if (unknown.Count < MaxChecked)
            {
                unknown.Add(id);
            }
        }

        if (unknown.Count == 0)
        {
            return visible;
        }

        // Which allowed library each item is in, by its ancestors.
        var libraries = await LibrariesAsync(source, userId, cancellationToken);
        var inLibrary = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var chunk in unknown.Chunk(Parallel))
        {
            var answers = await Task.WhenAll(chunk.Select(async id =>
                (Id: id, Ancestors: await source.Client.GetAncestorIdsAsync(source.Auth, userId, id, cancellationToken))));
            foreach (var (id, ancestors) in answers)
            {
                // An error for one item (Jellyfin 10.8 answers 500 for one the user can't open) hides that item only,
                // and isn't kept, so it's asked again next time.
                if (ancestors is null)
                {
                    continue;
                }

                if (ancestors.Select(MediaServerClient.SameItem).FirstOrDefault(libraries.Contains) is { } library)
                {
                    if (!inLibrary.TryGetValue(library, out var ids))
                    {
                        inLibrary[library] = ids = [];
                    }

                    ids.Add(id);
                }
                else
                {
                    Keep(prefix + id, false);
                }
            }
        }

        // Then whether the account finds each one in that library, which applies its parental rating and blocked tags:
        // one query per library, at most as many as there are items.
        foreach (var chunk in inLibrary.Chunk(Parallel))
        {
            var answers = await Task.WhenAll(chunk.Select(async entry =>
                (Ids: entry.Value, Found: await source.Client.GetItemsInLibraryAsync(source.Auth, userId, entry.Key, entry.Value, cancellationToken))));
            foreach (var (ids, found) in answers)
            {
                // An error hides these items without keeping the answer, as above.
                if (found is null)
                {
                    continue;
                }

                foreach (var id in ids)
                {
                    var shown = found.Contains(MediaServerClient.SameItem(id));
                    Keep(prefix + id, shown);
                    if (shown)
                    {
                        visible.Add(id);
                    }
                }
            }
        }

        return visible;
    }

    /// <summary>
    /// The libraries the account can open, as the library ids an item's ancestors name: its views, plus the libraries
    /// Jellyfin can show grouped into one view (whose view id is made up). Failing either fails the check.
    /// </summary>
    private async Task<IReadOnlySet<string>> LibrariesAsync(MediaSource source, string userId, CancellationToken cancellationToken)
    {
        var key = $"views\n{source.App.Type}\n{source.Connection.ServerKey}\n{userId}";
        if (_cache.TryGetValue(key, out IReadOnlySet<string>? cached) && cached is not null)
        {
            return cached;
        }

        var views = await source.Client.GetViewIdsAsync(source.Auth, userId, cancellationToken);
        var grouped = await source.Client.GetGroupableLibraryIdsAsync(source.Auth, userId, cancellationToken);
        IReadOnlySet<string> libraries = views.Union(grouped).ToHashSet(StringComparer.Ordinal);
        Keep(key, libraries);
        return libraries;
    }

    public void Dispose() => _cache.Dispose();

    private void Keep<T>(string key, T value) =>
        _cache.Set(key, value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });
}
