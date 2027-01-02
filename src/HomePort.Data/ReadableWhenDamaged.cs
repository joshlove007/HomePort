using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomePort.Data;

/// <summary>
/// Settings that are checked when they're read: <c>null</c>, <c>{}</c>, a <c>null</c> where the class has none and whatever
/// <see cref="IsWhole"/> turns down can't be read, like text that isn't JSON. Nothing HomePort saves looks like that.
/// </summary>
public abstract class CheckedSettings
{
    /// <summary>Whether what was read says what it has to. <paramref name="stored"/> tells what's missing from what has its default.</summary>
    protected internal virtual bool IsWhole(JsonElement stored) => true;

    /// <summary>Whether <paramref name="stored"/> has this field, compared as reading does.</summary>
    protected static bool Has(JsonElement stored, string name) =>
        stored.EnumerateObject().Any(field => string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Settings that signing in and Account &gt; Security read. While the stored ones can't be read, <see cref="SettingsStore.GetAsync{T}"/>
/// gives new ones instead of an error, so nobody is kept out over them. The admin API still says they can't be read.
/// </summary>
public abstract class ReadableWhenDamaged : CheckedSettings
{
    /// <summary>These aren't the stored ones, so only a page's whole form may be saved over those.</summary>
    [JsonIgnore]
    public bool Damaged { get; private set; }

    /// <summary>Sets what can't be known to what lets in less and asks for more. The defaults are often the looser ones.</summary>
    protected virtual void BeStrict()
    {
    }

    /// <summary>
    /// For the page that repairs them, which starts from what could still be read: what's in there but isn't a value HomePort knows,
    /// or only makes sense with something that's lost, becomes strict too.
    /// </summary>
    /// <param name="read">The fields that are stored and can be read.</param>
    /// <param name="lost">Those that are stored and can't; they have what <see cref="BeStrict"/> gives.</param>
    protected virtual void StayStrict(IReadOnlySet<string> read, IReadOnlySet<string> lost)
    {
    }

    internal void StandIn()
    {
        Damaged = true;
        BeStrict();
    }

    internal void PutTogether(IReadOnlySet<string> read, IReadOnlySet<string> lost)
    {
        Damaged = true;
        StayStrict(read, lost);
    }
}

/// <summary>
/// A text in a <see cref="CheckedSettings"/> that decides something, so a stored <c>null</c> can't be read. Any other text that
/// has no <c>null</c> is empty then: a text field that's cleared can save one.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DecidesAttribute : Attribute;

/// <summary>Stored settings that can't be read would have been changed a bit at a time. Their page's whole form repairs them.</summary>
public sealed class DamagedSettingsException : JsonException
{
    public DamagedSettingsException()
    {
    }

    public DamagedSettingsException(string message)
        : base(message)
    {
    }

    public DamagedSettingsException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
