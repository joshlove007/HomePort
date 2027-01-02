using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HomePort.Data;

/// <summary>
/// Typed settings: each section (for example <c>ldap</c>) is one row of JSON bound to a plain class the feature owns.
/// Secrets never go in these classes; keep them in <see cref="SecretStore"/> as <c>&lt;section&gt;.&lt;name&gt;</c>.
/// </summary>
public sealed partial class SettingsStore(HomePortDb db, TimeProvider time, ILogger<SettingsStore>? logger = null) : IIdentitySettingsStore
{
    // What was stored in a section when each HomePort (its logger) last said it, as a hash.
    private static readonly ConditionalWeakTable<ILogger, ConcurrentDictionary<string, string>> Said = [];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // For a CheckedSettings.
    private static readonly JsonSerializerOptions Whole = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { EmptyForNull } },
    };

    /// <summary>
    /// The saved settings, or a new <typeparamref name="T"/> (its defaults) when the section was never saved. What can't be read is a
    /// <see cref="JsonException"/>, except for a <see cref="ReadableWhenDamaged"/>.
    /// </summary>
    public async Task<T> GetAsync<T>(string section, CancellationToken cancellationToken = default)
        where T : class, new()
    {
        var settings = new T();
        if (settings is Dictionary<string, JsonNode?> bag)
        {
            // Read to be changed a bit and saved again, so all of it has to be readable.
            if (await ReadAsync(section, cancellationToken) is { } row)
            {
                Fill(bag, section, row.Json);
            }

            return settings;
        }

        if (settings is not CheckedSettings)
        {
            return (await IdentitySettings.GetAsync<T>(this, section, cancellationToken)).Value;
        }

        // Not through the shared code, which doesn't say that what's stored is null.
        return Checked<T>(section, (await ReadAsync(section, cancellationToken))?.Json);
    }

    /// <summary>
    /// Several sections in one query, for settings that are always needed together. Each goes through the same check as in
    /// <see cref="GetAsync{T}"/>, and nothing is kept: the next call reads them again.
    /// </summary>
    public async Task<Sections> ReadTogetherAsync(IReadOnlyCollection<string> sections, CancellationToken cancellationToken = default) =>
        new(this, sections, await db.Settings.AsNoTracking().Where(s => sections.Contains(s.Name)).Select(s => new { s.Name, s.Json })
            .ToDictionaryAsync(s => s.Name, s => s.Json, StringComparer.Ordinal, cancellationToken));

    /// <summary>What <see cref="ReadTogetherAsync"/> read.</summary>
    public sealed class Sections
    {
        private readonly SettingsStore _store;
        private readonly IReadOnlyCollection<string> _asked;
        private readonly Dictionary<string, string> _stored;

        internal Sections(SettingsStore store, IReadOnlyCollection<string> asked, Dictionary<string, string> stored) =>
            (_store, _asked, _stored) = (store, asked, stored);

        /// <summary>As <see cref="GetAsync{T}"/>. Only for a section that was asked for: another one would look like it was never saved.</summary>
        public T Get<T>(string section)
            where T : CheckedSettings, new() =>
            _asked.Contains(section) ? _store.Checked<T>(section, _stored.GetValueOrDefault(section))
                : throw new ArgumentException($"The settings '{section}' weren't read.", nameof(section));
    }

    private T Checked<T>(string section, string? json)
        where T : class, new()
    {
        var settings = new T();
        if (json is null)
        {
            return settings;
        }

        try
        {
            return (T)(object)Check(json, typeof(T));
        }
        catch (JsonException exception) when (settings is ReadableWhenDamaged)
        {
            // Some are read for every page, and it's the same news each time.
            var stored = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            if (logger is not null && Said.GetOrCreateValue(logger) is var logged &&
                (logged.TryGetValue(section, out var said) ? said != stored && logged.TryUpdate(section, stored, said) : logged.TryAdd(section, stored)))
            {
                LogDamaged(logger, exception, section);
            }
        }

        var strict = (settings as ReadableWhenDamaged)!;
        strict.StandIn();
        strict.NameLost(PutTogether(json, strict));
        return settings;
    }

    private static void Fill(Dictionary<string, JsonNode?> bag, string section, string json)
    {
        JsonNode? stored;
        try
        {
            stored = SettingsJson.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new DamagedSettingsException($"The stored settings '{section}' can't be read.", exception);
        }

        if (stored is not (null or JsonObject))
        {
            throw new DamagedSettingsException($"The stored settings '{section}' can't be read.");
        }

        foreach (var (name, value) in stored as JsonObject ?? [])
        {
            bag[name] = value?.DeepClone();
        }
    }

    /// <summary>
    /// As <see cref="GetAsync{T}"/>, for the page that repairs them and its save: every field that can still be read is there, so
    /// nothing is lost that the page doesn't show. They're still <see cref="ReadableWhenDamaged.Damaged"/>, and nobody signs in by them.
    /// </summary>
    public async Task<T> GetToRepairAsync<T>(string section, CancellationToken cancellationToken = default)
        where T : ReadableWhenDamaged, new()
    {
        var settings = await GetAsync<T>(section, cancellationToken);
        return settings.Damaged && await ReadAsync(section, cancellationToken) is { } stored ? (T)PutTogether(stored.Json, settings) : settings;
    }

    private static ReadableWhenDamaged PutTogether(string json, ReadableWhenDamaged strict)
    {
        try
        {
            using var document = SettingsJson.Open(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return strict;
            }

            var type = Whole.GetTypeInfo(strict.GetType());
            HashSet<string> missing = new(StringComparer.OrdinalIgnoreCase), lost = new(StringComparer.OrdinalIgnoreCase);
            var settings = (ReadableWhenDamaged)Filled(document.RootElement, JsonSerializer.SerializeToNode(strict, type)!.AsObject(), type, missing, lost).Deserialize(type)!;
            settings.PutTogether(document.RootElement, missing, lost);
            return settings;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return strict;
        }
    }

    /// <summary>
    /// The stored fields of a section read as <paramref name="type"/>, a <see cref="CheckedSettings"/>, that can't be read
    /// (<see cref="ReadableWhenDamaged.Lost"/>). Null when none of it can.
    /// </summary>
    public static IReadOnlySet<string>? LostFields(string json, Type type)
    {
        try
        {
            using var document = SettingsJson.Open(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            HashSet<string> missing = new(StringComparer.OrdinalIgnoreCase), lost = new(StringComparer.OrdinalIgnoreCase);
            Filled(document.RootElement, JsonSerializer.SerializeToNode(Activator.CreateInstance(type), type, Json)!.AsObject(), Whole.GetTypeInfo(type), missing, lost);
            return lost;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // What can be read of stored, also fields the class doesn't have, and strict's for every other field. One that isn't there is as
    // unknown as one that can't be read: its default may allow more.
    private static JsonObject Filled(JsonElement stored, JsonObject strict, JsonTypeInfo type, HashSet<string> missing, HashSet<string> lost, string path = "")
    {
        JsonObject filled = [];
        foreach (var field in SettingsJson.Fields(stored))
        {
            if (field.Name is null)
            {
                lost.Add(path + SettingsJson.NamelessField);
                continue;
            }

            var property = PropertyOf(type, field.Name);
            var name = property?.Name ?? field.Name;
            if (property is not null && field.Value.ValueKind == JsonValueKind.Object && strict[name] is JsonObject inner &&
                Whole.GetTypeInfo(property.PropertyType) is { Kind: JsonTypeInfoKind.Object } nested)
            {
                filled[name] = Filled(field.Value, inner, nested, missing, lost, $"{path}{name}.");
                continue;
            }

            if (!field.Readable || (property is not null && !CanBeRead(field.Value, property, type.Type)))
            {
                filled.Remove(name);
                lost.Add(path + name);
                continue;
            }

            filled[name] = JsonSerializer.SerializeToNode(field.Value);
        }

        foreach (var property in type.Properties.Where(p => p is { IsExtensionData: false, Get: not null, Set: not null } && !filled.ContainsKey(p.Name)))
        {
            filled[property.Name] = strict[property.Name]?.DeepClone();
            missing.Add(path + property.Name);
        }

        return filled;
    }

    // On its own, so one bad field doesn't take the others along.
    private static bool CanBeRead(JsonElement value, JsonPropertyInfo property, Type type)
    {
        try
        {
            new JsonObject { [property.Name] = JsonSerializer.SerializeToNode(value) }.Deserialize(type, Whole);
            return !HasNullEntry(value, property.PropertyType);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static JsonPropertyInfo? PropertyOf(JsonTypeInfo type, string name) =>
        type.Properties.FirstOrDefault(p => !p.IsExtensionData && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="json"/>, stored for a section read as <paramref name="type"/>, can't be read. Only a <see cref="CheckedSettings"/> is looked at.</summary>
    public static bool IsDamaged(string json, Type type)
    {
        if (!type.IsSubclassOf(typeof(CheckedSettings)))
        {
            return false;
        }

        try
        {
            Check(json, type);
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    // What's stored as a CheckedSettings, or a JsonException.
    private static CheckedSettings Check(string json, Type type)
    {
        using var document = SettingsJson.Open(json);
        var root = document.RootElement;
        try
        {
            if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Any() || HasNullEntry(root, type))
            {
                throw new JsonException("There's nothing in it, or nothing where a value has to be.");
            }

            if (root.Deserialize(type, Whole) is not CheckedSettings read || !read.IsWhole(root))
            {
                throw new JsonException("A value is missing, or not one HomePort knows.");
            }

            // Somebody else's field with half a character in it stops nobody from signing in, but it can't be written back either.
            // The audit log names it when the section is saved.
            if (read is ReadableWhenDamaged { Other: { } other })
            {
                foreach (var name in other.Where(field => SettingsJson.HasBrokenText(field.Value)).Select(field => field.Key).ToList())
                {
                    other.Remove(name);
                }
            }

            return read;
        }
        catch (InvalidOperationException exception)
        {
            throw new JsonException("A value doesn't fit.", exception);
        }
    }

    // A null in a list or dictionary, however deep: what's declared about their entries isn't checked when it's read, and no
    // checked settings have any that may be null. Fields the class doesn't have are somebody else's, so they're left alone.
    private static bool HasNullEntry(JsonElement value, Type type)
    {
        var info = Whole.GetTypeInfo(type);
        return (info.Kind, value.ValueKind) switch
        {
            (JsonTypeInfoKind.Object, JsonValueKind.Object) => value.EnumerateObject().Any(field =>
                PropertyOf(info, field.Name) is { } property && HasNullEntry(field.Value, property.PropertyType)),
            (JsonTypeInfoKind.Dictionary, JsonValueKind.Object) => value.EnumerateObject().Any(entry => IsNullEntry(entry.Value)),
            (JsonTypeInfoKind.Enumerable, JsonValueKind.Array) => value.EnumerateArray().Any(IsNullEntry),
            _ => false,
        };

        bool IsNullEntry(JsonElement entry) => entry.ValueKind == JsonValueKind.Null || HasNullEntry(entry, info.ElementType!);
    }

    private static void EmptyForNull(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
        {
            if (property is { IsSetNullable: false, Set: { } set } && property.PropertyType == typeof(string) &&
                property.AttributeProvider?.IsDefined(typeof(DecidesAttribute), inherit: false) != true)
            {
                property.IsSetNullable = true;
                property.Set = (target, value) => set(target, value ?? string.Empty);
            }
        }
    }

    /// <summary>
    /// As <see cref="GetAsync{T}"/>, for code that hands the settings on: a <c>null</c> where the class has none (from an edit by hand, say) is a
    /// <see cref="JsonException"/> too.
    /// </summary>
    public async Task<T> GetCheckedAsync<T>(string section, CancellationToken cancellationToken = default)
        where T : class, new()
    {
        if (typeof(T).IsSubclassOf(typeof(CheckedSettings)))
        {
            // By the same rules as GetAsync, so what one reads the other does too.
            return await ReadAsync(section, cancellationToken) is { } stored ? (T)(object)Check(stored.Json, typeof(T)) : new T();
        }

        return (await IdentitySettings.GetCheckedAsync<T>(this, section, cancellationToken)).Value;
    }

    /// <summary>
    /// Reads a section's JSON as <paramref name="type"/> exactly as <see cref="GetAsync{T}"/> does (the restore checks an
    /// archive's settings with it). Throws <see cref="JsonException"/> when the JSON doesn't fit the type.
    /// </summary>
    public static object? Deserialize(string json, Type type) => JsonSerializer.Deserialize(json, type, Json);

    /// <summary>
    /// Saves settings. Changing a bit of what stands in for some that can't be read (<see cref="ReadableWhenDamaged"/>) is a
    /// <see cref="DamagedSettingsException"/>, so nothing that may be repaired gets lost.
    /// </summary>
    public Task SaveAsync<T>(string section, T value, CancellationToken cancellationToken = default)
        where T : class =>
        value is ReadableWhenDamaged { Damaged: true }
            ? throw new DamagedSettingsException($"The stored settings '{section}' can't be read, so they can't be changed a bit at a time.")
            : SaveWholeAsync(section, value, cancellationToken);

    /// <summary>As <see cref="SaveAsync{T}"/>, for a page's whole form: it replaces what's stored also when that can't be read.</summary>
    public async Task SaveWholeAsync<T>(string section, T value, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);
        ArgumentNullException.ThrowIfNull(value);
        string json;
        try
        {
            json = JsonSerializer.Serialize(value, Json);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Half a character in something that's kept as it was stored.
            throw new DamagedSettingsException($"The stored settings '{section}' have a text in them that can't be read.", exception);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var row = await db.Settings.FindAsync([section], cancellationToken);
        if (row is null)
        {
            db.Settings.Add(new SettingsSection { Name = section, Json = json, Updated = now });
        }
        else
        {
            row.Json = json;
            row.Updated = now;
            // A long-lived context (a Blazor circuit) may already track this row; EF would then skip the UPDATE when
            // the JSON equals what this context last saved, even if another context changed the row since.
            var entry = db.Entry(row);
            entry.Property(r => r.Json).IsModified = true;
            entry.Property(r => r.Updated).IsModified = true;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>A section as stored, for the shared accounts code (<see cref="IdentitySettings"/>).</summary>
    public async Task<StoredSettings?> ReadAsync(string section, CancellationToken cancellationToken = default)
    {
        var row = await db.Settings.AsNoTracking().Where(s => s.Name == section).Select(s => new { s.Json, s.Updated }).FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : new(row.Json, VersionOf(row.Updated));
    }

    /// <summary>
    /// Writes a section only when it's still at <paramref name="expectedVersion"/> (null: never saved), in one statement, so
    /// two saves at once can't both win. Its version is when it was saved, and always later than the one it replaces.
    /// </summary>
    public async Task<bool> WriteAsync(string section, string json, string? expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);
        ArgumentNullException.ThrowIfNull(json);
        var now = time.GetUtcNow().UtcDateTime;
        if (expectedVersion is null)
        {
            return await db.Database.ExecuteSqlAsync(
                $"INSERT INTO Settings (Name, Json, Updated) VALUES ({section}, {json}, {now}) ON CONFLICT(Name) DO NOTHING", cancellationToken) == 1;
        }

        if (!long.TryParse(expectedVersion, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks >= DateTime.MaxValue.Ticks)
        {
            return false;
        }

        var expected = new DateTime(ticks, DateTimeKind.Utc);
        var updated = now > expected ? now : expected.AddTicks(1);
        return await db.Settings.Where(s => s.Name == section && s.Updated == expected)
            .ExecuteUpdateAsync(row => row.SetProperty(s => s.Json, json).SetProperty(s => s.Updated, updated), cancellationToken) == 1;
    }

    private static string VersionOf(DateTime updated) => updated.Ticks.ToString(CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Error, Message = "The stored settings '{Section}' can't be read, so HomePort uses strict ones for now. Save them again on their admin page or restore a backup.")]
    private static partial void LogDamaged(ILogger logger, Exception? exception, string section);
}
