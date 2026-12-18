using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>A widget on the homepage. Secret settings are not in <see cref="SettingsJson"/>; they live in <see cref="Secret"/>.</summary>
public sealed class HomepageItem
{
    public int Id { get; set; }

    /// <summary>Which widget this is, for example <c>plex</c> or <c>speedtest</c>.</summary>
    [MaxLength(50)]
    public required string Type { get; set; }

    public bool Enabled { get; set; }

    /// <summary>Lower is higher on the page.</summary>
    public int Order { get; set; }

    /// <summary>Callers with group id &lt;= this see the widget.</summary>
    public int RequiredGroupId { get; set; } = GroupLevels.User;

    /// <summary>The widget's own settings class, serialized.</summary>
    public string SettingsJson { get; set; } = "{}";
}
