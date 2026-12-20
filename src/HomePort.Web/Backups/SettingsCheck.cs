using System.Reflection;
using System.Text.Json;
using HomePort.Data;
using Microsoft.Data.Sqlite;

namespace HomePort.Web.Backups;

/// <summary>
/// Checks a restored database's settings with the types HomePort reads them as, so a section that is valid JSON but
/// doesn't fit its class (<c>gate</c> with <c>"proxyEnabled": "bad"</c>) is refused before the restore rather than
/// stopping HomePort when something reads it at startup. The known sections are the settings classes' own
/// <c>Section</c> constants (every <c>…Settings</c> class with one); sections with names made at run time
/// (<c>portal.user.&lt;id&gt;</c>, <c>oidc.&lt;provider&gt;</c>) are left to the code that reads them.
/// </summary>
internal static class SettingsCheck
{
    private static readonly Lazy<ILookup<string, Type>> Known = new(FindKnown);

    /// <summary>One line per section that doesn't fit its type, naming the section and the type, never the values.</summary>
    public static List<string> Problems(string databasePath)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Settings'";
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
            try
            {
                using var _ = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                problems.Add($"The settings section '{name}' isn't valid JSON; correct it in the source install, export again and restore that.");
                continue;
            }

            foreach (var type in Known.Value[name])
            {
                try
                {
                    SettingsStore.Deserialize(json, type);
                }
                catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
                {
                    problems.Add($"The settings section '{name}' can't be read by this HomePort ({type.Name}); correct it in the source install, export again and restore that.");
                    break;
                }
            }
        }

        return problems;
    }

    private static ILookup<string, Type> FindKnown() =>
        new[] { typeof(SettingsCheck).Assembly, typeof(SettingsStore).Assembly, typeof(Integrations.Pihole.PiholeSettings).Assembly }
            .Distinct()
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false } &&
                type.Name.EndsWith("Settings", StringComparison.Ordinal) && type.GetConstructor(Type.EmptyTypes) is not null)
            .Select(type => (Type: type, Field: type.GetField("Section", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)))
            .Where(pair => pair.Field is { IsLiteral: true } && pair.Field.FieldType == typeof(string))
            .ToLookup(pair => (string)pair.Field!.GetRawConstantValue()!, pair => pair.Type, StringComparer.Ordinal);
}
