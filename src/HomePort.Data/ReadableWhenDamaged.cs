using System.Text.Json.Serialization;

namespace HomePort.Data;

/// <summary>
/// Settings that signing in and Account &gt; Security read. While the stored ones can't be read, <see cref="SettingsStore.GetAsync{T}"/>
/// gives new ones instead of an error, so nobody is kept out over them. The admin API still says they can't be read.
/// </summary>
public abstract class ReadableWhenDamaged
{
    /// <summary>These aren't the stored ones, so only a page's whole form may be saved over those.</summary>
    [JsonIgnore]
    public bool Damaged { get; private set; }

    /// <summary>Sets what can't be known to what lets in less and asks for more. The defaults are often the looser ones.</summary>
    protected virtual void BeStrict()
    {
    }

    /// <summary>Whether what was read says what it has to. Otherwise it counts as damaged too.</summary>
    protected internal virtual bool IsWhole() => true;

    internal void StandIn()
    {
        Damaged = true;
        BeStrict();
    }
}
