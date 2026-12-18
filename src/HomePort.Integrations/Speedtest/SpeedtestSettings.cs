namespace HomePort.Integrations.Speedtest;

/// <summary>
/// The <c>homepage.speedtest</c> settings section (names fixed by docs/import.md). The widget reads the latest result
/// from a Speedtest-Tracker install at <see cref="Url"/>. There are no secrets: the endpoint it uses is public.
/// </summary>
public sealed class SpeedtestSettings
{
    public const int DefaultRefreshMs = 1_800_000;

    /// <summary>Speedtest-Tracker's address (<c>speedtestURL</c>).</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>The card's title (<c>speedtestHeader</c>).</summary>
    public string Header { get; set; } = "Speedtest";

    /// <summary>Whether the title is shown (<c>speedtestHeaderToggle</c>).</summary>
    public bool HeaderToggle { get; set; } = true;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    /// <summary>How often the card reloads, in ms (<c>homepageSpeedtestRefresh</c>); 0 loads it once.</summary>
    public int RefreshMs { get; set; } = DefaultRefreshMs;
}
