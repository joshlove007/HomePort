using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Data;

/// <summary>
/// Typed settings: each section (for example <c>ldap</c>) is one row of JSON bound to a plain class the feature owns.
/// Secrets never go in these classes; keep them in <see cref="SecretStore"/> as <c>&lt;section&gt;.&lt;name&gt;</c>.
/// </summary>
public sealed class SettingsStore(HomePortDb db, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The saved settings, or a new <typeparamref name="T"/> (its defaults) when the section was never saved.</summary>
    public async Task<T> GetAsync<T>(string section, CancellationToken cancellationToken = default)
        where T : class, new()
    {
        var json = await db.Settings.AsNoTracking()
            .Where(s => s.Name == section)
            .Select(s => s.Json)
            .FirstOrDefaultAsync(cancellationToken);
        return json is null ? new T() : JsonSerializer.Deserialize<T>(json, Json) ?? new T();
    }

    public async Task SaveAsync<T>(string section, T value, CancellationToken cancellationToken = default)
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
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
