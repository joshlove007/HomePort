using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Plugins.Speedtest;

/// <summary>
/// The SpeedTest plugin's settings section <c>speedtest</c> (names fixed by docs/import.md: <c>SPEEDTEST-enabled</c>
/// and <c>SPEEDTEST-Auth-include</c>).
/// </summary>
internal sealed class SpeedtestSettings
{
    public const string Section = "speedtest";

    public bool Enabled { get; set; }

    /// <summary>Least privileged group that may run the test (callers with group id &lt;= this).</summary>
    public int MenuGroupId { get; set; } = GroupLevels.CoAdmin;

    /// <summary>What a newer version wrote, kept when this section is saved again.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>
    /// The saved settings. A section that can't be read counts as never saved, so the test stays off and the pages that
    /// ask (every header, the portal menu, the Plugins page) still load.
    /// </summary>
    public static async Task<SpeedtestSettings> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<SpeedtestSettings>(Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new SpeedtestSettings();
        }
    }
}
