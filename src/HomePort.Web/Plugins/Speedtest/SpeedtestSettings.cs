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
}
