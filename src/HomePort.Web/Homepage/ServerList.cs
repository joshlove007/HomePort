using HomePort.Data;

namespace HomePort.Web.Homepage;

/// <summary>
/// The rows of <c>ServerRows</c>: a widget's servers, stored as two comma-separated lists (Organizr's format), one row each.
/// Rows nobody changed give back exactly the text they came from.
/// </summary>
internal sealed class ServerList
{
    private readonly string _urls;
    private readonly string _keys;
    private readonly string? _version;
    private readonly int _saved;

    /// <param name="urls">The URLs as stored.</param>
    /// <param name="keys">The keys: the mask when there are stored ones, else what was typed.</param>
    /// <param name="version">Which save of the stored keys the mask stands for (<see cref="SecretStore.VersionAsync"/>).</param>
    public ServerList(string? urls, string? keys, string? version = null)
    {
        _version = version;
        _urls = urls ?? string.Empty;
        _keys = keys ?? string.Empty;
        var parts = _urls.Split(',');
        var stored = SecretStore.IsMasked(_keys);
        var typed = parts.Length > 1 ? _keys.Split(',') : [_keys];
        // An empty place keeps its number, as the stored keys pair with the URLs by place, but gets no row.
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts.Length == 1 || !string.IsNullOrWhiteSpace(parts[i]))
            {
                Rows.Add(new Row { Url = parts[i].Trim(), Key = stored ? SecretStore.Masked : typed.ElementAtOrDefault(i) ?? string.Empty, Place = stored ? i : null });
            }
        }

        if (Rows.Count == 0)
        {
            Rows.Add(new Row());
        }

        _saved = Rows.Count;
        _start = [.. Rows.Select(row => (row, row.Url, row.Key))];
    }

    private readonly List<(Row Row, string Url, string Key)> _start;

    public List<Row> Rows { get; } = [];

    public string Urls => Unchanged ? _urls : string.Join(',', Used.Select(row => row.Url.Trim()));

    public string Keys
    {
        get
        {
            if (Unchanged)
            {
                return _keys;
            }

            var used = Used;
            if (used.All(row => string.IsNullOrEmpty(row.Key)))
            {
                return string.Empty;
            }

            // Without a URL there's nothing to pair a stored key with: it stays as it is.
            return used is [var only] && string.IsNullOrWhiteSpace(only.Url) ? only.Key : string.Join(',', used.Select(row => row is { Place: { } place } && SecretStore.IsMasked(row.Key) ? ServerKeys.Kept(place, _version) : row.Key));
        }
    }

    /// <summary>A row's URL as typed. A pasted list becomes a row each.</summary>
    public void SetUrl(Row row, string? text)
    {
        var parts = (text ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        row.Url = parts.Length > 1 ? parts[0] : (text ?? string.Empty).Replace(",", string.Empty, StringComparison.Ordinal);
        Rows.InsertRange(Rows.IndexOf(row) + 1, parts.Skip(1).Select(url => new Row { Url = url }));
    }

    /// <summary>Whether a key was typed for a server that has no URL yet, next to other servers. A save refuses it (<see cref="ServerKeys.MissingUrl"/>).</summary>
    public bool MissesUrl(Row row) => Rows.Count > 1 && string.IsNullOrWhiteSpace(row.Url) && HasTypedKey(row);

    // Rows without a URL or a typed key aren't servers (yet). One is kept, so a key can be typed first.
    private List<Row> Used => Rows.Where(row => !string.IsNullOrWhiteSpace(row.Url) || HasTypedKey(row)).ToList() is { Count: > 0 } used ? used : [Rows[0]];

    private static bool HasTypedKey(Row row) => !string.IsNullOrWhiteSpace(row.Key) && !SecretStore.IsMasked(row.Key);

    private bool Unchanged
    {
        get
        {
            var used = Used;
            return used.Count == _saved && used.Zip(_start).All(pair => pair.First == pair.Second.Row && pair.First.Url == pair.Second.Url && pair.First.Key == pair.Second.Key);
        }
    }

    public sealed class Row
    {
        public string Url { get; set; } = string.Empty;

        public string Key { get; set; } = string.Empty;

        /// <summary>Which saved server's key the mask stands for.</summary>
        public int? Place { get; init; }
    }
}
