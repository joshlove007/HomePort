using System.Text.Json.Nodes;

namespace HomePort.Integrations.Netdata;

/// <summary>
/// The Netdata widget's settings, section <c>homepage.netdata</c>; the seven chart slots are in
/// <see cref="NetdataChartSettings"/> sections (names and defaults are the importer's contract in docs/import.md).
/// Netdata's API needs no key, so there is no secret.
/// </summary>
public sealed class NetdataSettings
{
    public const string Section = "homepage.netdata";

    public string Url { get; set; } = string.Empty;

    public bool DisableCertCheck { get; set; }

    public bool UseCustomCertificate { get; set; }

    public int RefreshMs { get; set; } = 10_000;

    /// <summary>
    /// Admin-defined charts a slot's <see cref="NetdataChartSettings.Data"/> can name, as
    /// <c>{"name": {"chart": "net.eth0", "dimensions": "received", "units": "kilobits/s", "percentage": false, "max": 1000}}</c>
    /// (see <see cref="NetdataMetrics"/>). Kept as JSON: an entry HomePort can't read is ignored, never an error.
    /// </summary>
    public JsonObject Custom { get; set; } = [];

    /// <summary>Where Netdata is; null when the URL is empty or not a usable http(s) URL. The shared fixed timeout applies.</summary>
    public IntegrationServer? Server() => IntegrationServer.Create(Url, DisableCertCheck, UseCustomCertificate);
}

/// <summary>One of the seven chart slots, section <c>homepage.netdata.chart&lt;n&gt;</c> (Organizr's <c>netdata&lt;n&gt;...</c> keys).</summary>
public sealed class NetdataChartSettings
{
    public const int Slots = 7;

    public bool Enabled { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>How it's drawn: <c>gauge</c> (half circle, the default), <c>easypiechart</c> (ring) or <c>line</c>.</summary>
    public string Chart { get; set; } = string.Empty;

    /// <summary>What it shows: a built-in metric (<see cref="NetdataMetrics.BuiltIn"/>) or the name of a custom chart.</summary>
    public string Data { get; set; } = string.Empty;

    /// <summary>A hex colour such as <c>#14b8a6</c>; anything else uses the theme's colour.</summary>
    public string Colour { get; set; } = string.Empty;

    /// <summary><c>sm</c>, <c>md</c> (the default) or <c>lg</c>.</summary>
    public string Size { get; set; } = string.Empty;

    /// <summary>Shown on small screens (phones).</summary>
    public bool Sm { get; set; } = true;

    /// <summary>Shown on medium screens (tablets).</summary>
    public bool Md { get; set; } = true;

    /// <summary>Shown on large screens.</summary>
    public bool Lg { get; set; } = true;

    public static string SectionFor(int slot) => $"{NetdataSettings.Section}.chart{slot}";
}
