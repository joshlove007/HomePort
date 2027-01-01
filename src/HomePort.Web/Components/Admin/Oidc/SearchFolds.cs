namespace HomePort.Web.Components.Admin.Oidc;

/// <summary>
/// Which folded sections of a searchable page are open. Without a search each one is as the person left it. A search opens
/// every section with results; folding one then holds for that search only, so the next one can't hide what it found.
/// </summary>
internal sealed class SearchFolds
{
    private readonly HashSet<string> _opened = [];
    private readonly HashSet<string> _foldedInSearch = [];
    private string _search = string.Empty;

    /// <summary>The same words again, with a space or in capitals, aren't a new search.</summary>
    public void Search(string? text)
    {
        var search = text?.Trim() ?? string.Empty;
        if (!string.Equals(search, _search, StringComparison.OrdinalIgnoreCase))
        {
            _search = search;
            _foldedInSearch.Clear();
        }
    }

    /// <param name="found">How many rows the section shows now.</param>
    public bool IsOpen(string section, int found) =>
        _search.Length == 0 ? _opened.Contains(section) : found > 0 && !_foldedInSearch.Contains(section);

    public void Toggle(string section)
    {
        var changed = _search.Length == 0 ? _opened : _foldedInSearch;
        if (!changed.Remove(section))
        {
            changed.Add(section);
        }
    }
}
