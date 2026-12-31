using System.Text.Json;
using System.Text.Json.Nodes;

namespace HomePort.Web.Admin;

/// <summary>Which fields of some settings a save changed, by their JSON names, for its audit entry. Never the values.</summary>
internal static class ChangedFields
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The names, a nested one as <c>webhook.allowLan</c>.</summary>
    public static List<string> Between<T>(T before, T after)
        where T : class
    {
        var names = new List<string>();
        Compare(JsonSerializer.SerializeToNode(before, Json)!.AsObject(), JsonSerializer.SerializeToNode(after, Json)!.AsObject(), string.Empty, names);
        return names;
    }

    /// <summary><paramref name="names"/> as the audit log lists them.</summary>
    public static string Words(IReadOnlyCollection<string> names) => names.Count == 0 ? "nothing changed" : string.Join(", ", names);

    private static void Compare(JsonObject before, JsonObject after, string prefix, List<string> names)
    {
        foreach (var name in after.Select(field => field.Key).Union(before.Select(field => field.Key), StringComparer.Ordinal))
        {
            var (old, now) = (before[name], after[name]);
            if (old is JsonObject oldObject && now is JsonObject nowObject)
            {
                Compare(oldObject, nowObject, $"{prefix}{name}.", names);
            }
            else if (!JsonNode.DeepEquals(old, now))
            {
                names.Add(prefix + name);
            }
        }
    }
}
