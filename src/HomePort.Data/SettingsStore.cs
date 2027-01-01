using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HomePort.Data;

/// <summary>
/// Typed settings: each section (for example <c>ldap</c>) is one row of JSON bound to a plain class the feature owns.
/// Secrets never go in these classes; keep them in <see cref="SecretStore"/> as <c>&lt;section&gt;.&lt;name&gt;</c>.
/// </summary>
public sealed partial class SettingsStore(HomePortDb db, TimeProvider time, ILogger<SettingsStore>? logger = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Checked = new(JsonSerializerDefaults.Web) { RespectNullableAnnotations = true };

    /// <summary>
    /// The saved settings, or a new <typeparamref name="T"/> (its defaults) when the section was never saved. What can't be read is a
    /// <see cref="JsonException"/>, except for a <see cref="ReadableWhenDamaged"/>.
    /// </summary>
    public async Task<T> GetAsync<T>(string section, CancellationToken cancellationToken = default)
        where T : class, new()
    {
        var json = await db.Settings.AsNoTracking()
            .Where(s => s.Name == section)
            .Select(s => s.Json)
            .FirstOrDefaultAsync(cancellationToken);
        if (json is null)
        {
            return new T();
        }

        var strict = new T();
        JsonException? problem = null;
        try
        {
            var read = JsonSerializer.Deserialize<T>(json, Json);
            if (strict is not ReadableWhenDamaged || (read as ReadableWhenDamaged)?.IsWhole() == true)
            {
                return read ?? strict;
            }
        }
        catch (JsonException exception) when (strict is ReadableWhenDamaged)
        {
            problem = exception;
        }

        (strict as ReadableWhenDamaged)!.StandIn();
        if (logger is not null)
        {
            LogDamaged(logger, problem, section);
        }

        return strict;
    }

    /// <summary>
    /// As <see cref="GetAsync{T}"/>, for code that hands the settings on: a <c>null</c> where the class has none (from an edit by hand, say) is a
    /// <see cref="JsonException"/> too.
    /// </summary>
    public async Task<T> GetCheckedAsync<T>(string section, CancellationToken cancellationToken = default)
        where T : class, new()
    {
        var json = await db.Settings.AsNoTracking().Where(s => s.Name == section).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        return json is null ? new T() : JsonSerializer.Deserialize<T>(json, Checked) ?? new T();
    }

    /// <summary>
    /// Reads a section's JSON as <paramref name="type"/> exactly as <see cref="GetAsync{T}"/> does (the restore checks an
    /// archive's settings with it). Throws <see cref="JsonException"/> when the JSON doesn't fit the type.
    /// </summary>
    public static object? Deserialize(string json, Type type) => JsonSerializer.Deserialize(json, type, Json);

    /// <summary>
    /// Saves settings. Changing a bit of what stands in for some that can't be read (<see cref="ReadableWhenDamaged"/>) is a
    /// <see cref="JsonException"/>, so nothing that may be repaired gets lost.
    /// </summary>
    public Task SaveAsync<T>(string section, T value, CancellationToken cancellationToken = default)
        where T : class =>
        value is ReadableWhenDamaged { Damaged: true }
            ? throw new JsonException($"The stored settings '{section}' can't be read, so they can't be changed a bit at a time.")
            : SaveWholeAsync(section, value, cancellationToken);

    /// <summary>As <see cref="SaveAsync{T}"/>, for a page's whole form: it replaces what's stored also when that can't be read.</summary>
    public async Task SaveWholeAsync<T>(string section, T value, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);
        ArgumentNullException.ThrowIfNull(value);
        var json = JsonSerializer.Serialize(value, Json);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "The stored settings '{Section}' can't be read, so HomePort uses strict ones for now. Save them again on their admin page or restore a backup.")]
    private static partial void LogDamaged(ILogger logger, Exception? exception, string section);
}
