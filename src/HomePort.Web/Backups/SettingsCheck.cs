using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using HomePort.Web.Auth.Oidc;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>
/// Checks a restored database's settings with the types HomePort reads them as, so a section that is valid JSON but
/// doesn't fit its class (<c>gate</c> with <c>"proxyEnabled": "bad"</c>) is refused before the restore rather than
/// stopping HomePort when something reads it at startup. The known sections are the settings classes' own
/// <c>Section</c> constants (every <c>…Settings</c> class with one, and every <see cref="CheckedSettings"/>); sections with names made at run time
/// (<c>portal.user.&lt;id&gt;</c>) are left to the code that reads them, except single sign-on's providers.
/// </summary>
internal static class SettingsCheck
{
    private static readonly Lazy<ILookup<string, Type>> Known = new(FindKnown);

    /// <summary>Each known section with the classes it's read as.</summary>
    internal static ILookup<string, Type> KnownSections => Known.Value;

    /// <summary>The classes <paramref name="section"/> is read as, those of a provider (<c>oidc.&lt;provider&gt;</c>) included.</summary>
    internal static IEnumerable<Type> TypesOf(string section) =>
        section.StartsWith(OidcSettings.Section + ".", StringComparison.Ordinal) ? [typeof(OidcProviderSettings)] : Known.Value[section];

    /// <summary>
    /// Whether HomePort can read <paramref name="json"/>, stored as <paramref name="section"/>. The import and the config API write
    /// over nothing else. As for a restore (<see cref="Problems"/>), a <c>null</c> where the class has none can't: only <see cref="CheckedSettings"/>
    /// were ever saved with a <c>null</c> text, and they read it as empty.
    /// </summary>
    public static bool CanBeRead(string section, string json)
    {
        try
        {
            return SettingsJson.ParseObject(json) is not null && TypesOf(section).All(type => Fits(json, type));
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The stored fields of <paramref name="section"/> that can't be read, by the rules of <see cref="CanBeRead"/>: their names, never
    /// what's in them. Null when nobody can tell which, or none of it can be read.
    /// </summary>
    public static IReadOnlySet<string>? LostFields(string section, string json)
    {
        HashSet<string> lost = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = SettingsJson.Open(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var fields = SettingsJson.Fields(document.RootElement).ToList();
            lost.UnionWith(fields.Where(field => !field.Readable).Select(field => field.Name ?? SettingsJson.NamelessField));
            foreach (var type in TypesOf(section))
            {
                if (IsChecked(type))
                {
                    if (SettingsStore.LostFields(json, type) is not { } ofType)
                    {
                        return null;
                    }

                    lost.UnionWith(ofType);
                    continue;
                }

                // Each on its own, so one bad field doesn't take the others along.
                lost.UnionWith(fields
                    .Where(field => field.Readable && !Fits(new JsonObject { [field.Name!] = JsonSerializer.SerializeToNode(field.Value) }.ToJsonString(), type))
                    .Select(field => field.Name!));
            }
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }

        return lost.Count == 0 && !CanBeRead(section, json) ? null : lost;
    }

    // The one rule for a section and for a field of it. A CheckedSettings has its own, and reads a null text as empty.
    private static bool Fits(string json, Type type)
    {
        try
        {
            return IsChecked(type) ? !SettingsStore.IsDamaged(json, type) : SettingsStore.Deserialize(json, type) is { } value && MissingValue(value, type.Name, 0) is null;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether only the whole form of its page, or a backup, may repair <paramref name="section"/>: what it's read as decides who
    /// signs in, and can't be read a bit at a time. The app sign-ons (<see cref="Sso.AppSignOnSettings"/>) only follow a sign-in.
    /// </summary>
    public static bool NeedsItsPage(string section) =>
        TypesOf(section).Any(type => IsChecked(type) && !type.IsSubclassOf(typeof(Sso.AppSignOnSettings)));

    // Their own rules say what has to be there, and read a null text as empty.
    private static bool IsChecked(Type type) => type.IsSubclassOf(typeof(CheckedSettings));

    /// <summary>
    /// One line per section HomePort couldn't read (<see cref="CanBeRead"/>), known or not, naming the section and the type, never the values.
    /// One that's empty (<c>{}</c>) stops no restore, as it never did: HomePort reads it as damaged then, with the strict choices, until an
    /// Admin sets it up again. <paramref name="notes"/> gets that.
    /// </summary>
    public static List<string> Problems(string databasePath, List<string>? notes = null)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Settings' COLLATE NOCASE";
            if (Convert.ToInt64(exists.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0)
            {
                return [];
            }
        }

        var problems = new List<string>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name, Json FROM \"Settings\" ORDER BY Name";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var (name, json) = (reader.GetString(0), reader.IsDBNull(1) ? "{}" : reader.GetString(1));
            if (CanBeRead(name, json))
            {
                continue;
            }

            // The rest only says why not.
            JsonNode? root;
            try
            {
                root = SettingsJson.Parse(json);
            }
            catch (JsonException)
            {
                problems.Add($"The settings section '{name}' {(SettingsJson.HasBrokenText(json) ? "has half a character in a name or a text" : "isn't valid JSON")}; correct it in the source install, export again and restore that.");
                continue;
            }

            if (root is JsonObject { Count: 0 })
            {
                notes?.Add($"The settings section '{name}' is empty. After the restore HomePort goes by strict choices for it until an Admin sets it up again on its page.");
                continue;
            }

            if (root is not JsonObject)
            {
                problems.Add($"The settings section '{name}' has no fields, only {(root is null ? "null" : "a list or a single value")}; correct it in the source install, export again and restore that.");
                continue;
            }

            if (TypesOf(name).FirstOrDefault(type => SettingsStore.IsDamaged(json, type)) is { } damaged)
            {
                problems.Add($"The settings section '{name}' can't be read by this HomePort ({damaged.Name}); correct it in the source install, export again and restore that.");
                continue;
            }

            foreach (var type in TypesOf(name).Where(type => !IsChecked(type)))
            {
                string? missing;
                try
                {
                    missing = SettingsStore.Deserialize(json, type) is { } value ? MissingValue(value, type.Name, 0) : type.Name;
                }
                catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
                {
                    problems.Add($"The settings section '{name}' can't be read by this HomePort ({type.Name}); correct it in the source install, export again and restore that.");
                    break;
                }

                if (missing is not null)
                {
                    problems.Add($"The settings section '{name}' has no value where HomePort needs one ({missing}); correct it in the source install, export again and restore that.");
                    break;
                }
            }
        }

        return problems;
    }

    // A null where the class says there's always a value (a list, a list entry, a nested settings object): JSON's null
    // gets past the deserializer, and the code reading the section would throw later. Returns the path to it, or null.
    private static string? MissingValue(object value, string path, int depth)
    {
        if (depth > 8)
        {
            return null;
        }

        var nullability = new NullabilityInfoContext();
        foreach (var property in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
        {
            var info = nullability.Create(property);
            var at = $"{path}.{property.Name}";
            object? item;
            try
            {
                item = property.GetValue(value);
            }
            catch (TargetInvocationException)
            {
                continue;
            }

            // Declared never null (strings included) and given a value by the class itself: a null from the JSON would
            // break the code that reads it. A property the class leaves null by default isn't one it relies on.
            if (item is null)
            {
                if (info.ReadState == NullabilityState.NotNull && DefaultOf(value.GetType(), property) is not null)
                {
                    return at;
                }

                continue;
            }

            if (item is IDictionary dictionary)
            {
                var valueInfo = info.GenericTypeArguments is [_, var second] ? second : null;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (Check(entry.Value, valueInfo, $"{at}[{entry.Key}]") is { } found)
                    {
                        return found;
                    }
                }
            }
            else if (item is IEnumerable sequence and not string)
            {
                var elementInfo = info.ElementType ?? (info.GenericTypeArguments is [var only] ? only : null);
                var index = 0;
                foreach (var element in sequence)
                {
                    if (Check(element, elementInfo, $"{at}[{index++}]") is { } found)
                    {
                        return found;
                    }
                }
            }
            else if (IsSettingsObject(item.GetType()) && MissingValue(item, at, depth + 1) is { } nested)
            {
                return nested;
            }
        }

        return null;

        string? Check(object? element, NullabilityInfo? elementInfo, string elementPath) =>
            element is null ? (elementInfo?.ReadState == NullabilityState.NotNull ? elementPath : null)
            : IsSettingsObject(element.GetType()) ? MissingValue(element, elementPath, depth + 1)
            : null;
    }

    private static object? DefaultOf(Type type, PropertyInfo property)
    {
        try
        {
            return Activator.CreateInstance(type) is { } fresh ? property.GetValue(fresh) : null;
        }
        catch (Exception exception) when (exception is MissingMethodException or TargetInvocationException or MemberAccessException)
        {
            return null;
        }
    }

    // HomePort's own classes; strings, numbers, JSON elements and the like hold no settings of their own.
    private static bool IsSettingsObject(Type type) =>
        type.IsClass && type != typeof(string) && type.Namespace?.StartsWith("HomePort", StringComparison.Ordinal) == true;

    private static ILookup<string, Type> FindKnown() =>
        new[] { typeof(SettingsCheck).Assembly, typeof(SettingsStore).Assembly, typeof(Integrations.Pihole.PiholeSettings).Assembly }
            .Distinct()
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } &&
                (type.Name.EndsWith("Settings", StringComparison.Ordinal) || IsChecked(type)) && type.GetConstructor(Type.EmptyTypes) is not null)
            .Select(type => (Type: type, Field: type.GetField("Section", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)))
            .Where(pair => pair.Field is { IsLiteral: true } && pair.Field.FieldType == typeof(string))
            .ToLookup(pair => (string)pair.Field!.GetRawConstantValue()!, pair => pair.Type, StringComparer.Ordinal);
}
