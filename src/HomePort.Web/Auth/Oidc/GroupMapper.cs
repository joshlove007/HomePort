using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Web.Auth.Oidc;

/// <summary>Turns identity provider groups into a HomePort group (docs/spec/auth-and-sso.md §6.2 step 6).</summary>
internal static class GroupMapper
{
    /// <summary>
    /// The mapped group id, or null when no group matched. For each group value the variants from
    /// <see cref="Variants"/> are tried in order and the first one in <paramref name="mappings"/> counts. Then
    /// <c>first</c> takes the first match in claim order, <c>highest_privilege</c> the smallest id and
    /// <c>lowest_privilege</c> the largest.
    /// </summary>
    public static int? Map(IEnumerable<string> groups, IReadOnlyDictionary<string, int> mappings, string mode)
    {
        if (mappings.Count == 0)
        {
            return null;
        }

        var table = Table(mappings);
        return Pick(groups.Select(group => Find(table, group)?.Id), mode);
    }

    /// <summary>The mappings as they're looked up: trimmed, without case, the first of two spellings.</summary>
    internal static Dictionary<string, int> Table(IReadOnlyDictionary<string, int> mappings)
    {
        var table = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, id) in mappings)
        {
            table.TryAdd(key.Trim(), id);
        }

        return table;
    }

    /// <summary>The mapping that counts for one group value, or null.</summary>
    internal static (string Key, int Id)? Find(Dictionary<string, int> table, string group) => Keys(table, group) is [var key, ..] ? (key, table[key]) : null;

    /// <summary>
    /// Every mapping that finds this group value, the one that counts first. "Crew@example.test/Owners" is found by "Owners" and by
    /// "Crew": when one of them waits for an Admin, sign-in lets the value wait, whichever is first (<see cref="MappedMatch"/>).
    /// </summary>
    internal static List<string> Keys(Dictionary<string, int> table, string group) => [.. Variants(group).Where(table.ContainsKey)];

    /// <summary>Which of somebody's mapped groups counts, in the order the provider lists them; null is one no mapping matches.</summary>
    internal static int? Pick(IEnumerable<int?> mapped, string mode)
    {
        var matched = mapped.OfType<int>().ToList();
        return matched.Count == 0 ? null : mode switch
        {
            OidcSettings.ModeHighest => matched.Min(),
            OidcSettings.ModeFirst or "" => matched[0],
            // Also for one HomePort doesn't know: the group with the fewest rights.
            _ => matched.Max(),
        };
    }

    /// <summary>
    /// The forms a group value is looked up in: as sent, without a leading <c>/</c>, its last <c>/</c> segment, then
    /// each of those after a <c>DOMAIN\</c> prefix and before an <c>@</c>.
    /// </summary>
    internal static IEnumerable<string> Variants(string value)
    {
        var bases = new[] { value, value.StartsWith('/') ? value[1..] : value, value[(value.LastIndexOf('/') + 1)..] };
        var afterDomain = bases.Select(b => b[(b.LastIndexOf('\\') + 1)..]);
        var beforeAt = bases.Concat(afterDomain).Select(b => b.Contains('@', StringComparison.Ordinal) ? b[..b.IndexOf('@', StringComparison.Ordinal)] : b);
        return bases.Concat(afterDomain).Concat(beforeAt).Select(v => v.Trim()).Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether both can be ways to write the same group: one is a form of the other, or of the other with a path, a <c>DOMAIN\</c> or
    /// an <c>@</c> and what follows. It doesn't say that no value is found by both when it's false: any two names have one that is
    /// ("Crew@example.test/Owners"). "Owners" is another name than "Crew" all the same, and the question before its save names it.
    /// </summary>
    internal static bool CanMatchTheSame(string a, string b)
    {
        // Either name itself, or one that both are a shorter form of: a DOMAIN\ or path before the one, an @ and more after the other.
        return new[] { a, b, b + After(a), a + After(b) }.Select(Variants).Any(forms => Has(forms, a) && Has(forms, b));

        static string After(string name) => name.IndexOf('@', StringComparison.Ordinal) is >= 0 and var at ? name[at..] : string.Empty;
        static bool Has(IEnumerable<string> forms, string name) => forms.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions MappingJson = new() { NumberHandling = JsonNumberHandling.AllowReadingFromString, WriteIndented = true };

    /// <summary>The mappings as the JSON object admins edit, for example <c>{"HomePort Admins": 0}</c>.</summary>
    public static string Format(IReadOnlyDictionary<string, int> mappings) =>
        mappings.Count == 0 ? string.Empty : JsonSerializer.Serialize(mappings, MappingJson);

    /// <summary>Parses what an admin typed; empty text or <c>{}</c> is no mappings. Ids may be numbers or numeric strings, as Organizr stored them.</summary>
    public static bool TryParse(string? text, out Dictionary<string, int> mappings, [NotNullWhen(false)] out string? error)
    {
        mappings = [];
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        try
        {
            mappings = JsonSerializer.Deserialize<Dictionary<string, int>>(text, MappingJson) ?? [];
            return true;
        }
        catch (JsonException)
        {
            error = "Group mappings must be a JSON object of group name to HomePort group id, like {\"HomePort Admins\": 0}.";
            return false;
        }
    }
}
