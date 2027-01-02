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

    /// <summary>Properties other code (or a newer version) wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>
    /// Which stored fields can't be read, for example <c>useSsl</c> or <c>groups.mappings</c>: their names, never what's in them.
    /// Null when they all can, or nothing can.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyCollection<string>? Lost => _lost;

    private HashSet<string>? _lost;

    /// <summary>
    /// The fields that aren't stored or can't be read, so they have a strict choice here. Null when these are the stored settings, or only
    /// stand in for them: then nothing in here says what was stored.
    /// </summary>
    [JsonIgnore]
    public IReadOnlySet<string>? Missing { get; private set; }

    /// <summary>Whether <paramref name="property"/>, or a part of it, is stored and can't be read. Unlike a missing one, it was set to something.</summary>
    protected bool IsLost(string property) =>
        _lost?.Any(name => name.Equals(property, StringComparison.OrdinalIgnoreCase) || name.StartsWith(property + ".", StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>For <see cref="StayStrict"/>: what's stored in <paramref name="property"/> is no value HomePort knows.</summary>
    protected void NotKnown(string property) => _lost!.Add(JsonNamingPolicy.CamelCase.ConvertName(property));

    /// <summary>Sets what can't be known to what lets in less and asks for more. The defaults are often the looser ones.</summary>
    protected virtual void BeStrict()
    {
    }

    /// <summary>
    /// For the page that repairs them, which starts from what could still be read and has <see cref="BeStrict"/>'s for the rest: what
    /// isn't a value HomePort knows, or only makes sense with something that's missing, becomes strict too.
    /// </summary>
    /// <param name="missing">The fields that aren't stored or can't be read (<see cref="IsLost"/>), <c>groups.mappings</c> for one inside another.</param>
    protected virtual void StayStrict(IReadOnlySet<string> missing)
    {
    }

    /// <summary>
    /// For settings that are a list of things on their own (the docked apps): keeps those of <paramref name="stored"/> that can still be
    /// read, when one of them can't.
    /// </summary>
    protected virtual void KeepEntries(JsonElement stored)
    {
    }

    internal void StandIn()
    {
        Damaged = true;
        BeStrict();
    }

    /// <summary>So that the ones that stand in can say it too.</summary>
    internal void NameLost(ReadableWhenDamaged left) => _lost = left._lost;

    internal void PutTogether(JsonElement stored, IReadOnlySet<string> missing, HashSet<string> lost)
    {
        Damaged = true;
        _lost = lost;
        Missing = missing;
        StayStrict(missing);
        KeepEntries(stored);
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
