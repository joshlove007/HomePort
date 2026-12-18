namespace HomePort.Import;

// The monitoring widgets' keys (Uptime Kuma, Healthchecks, Netdata), spread into the lists in SettingsMap.cs. Methods,
// not fields: static fields in partial files initialise in an unspecified order.
public static partial class SettingsMap
{
    private static SettingRule[] MonitorSettings() =>
    [
        new("homepage.uptimekuma", "url", "uptimeKumaURL", Text, ""),
        new("homepage.uptimekuma", "header", "homepageUptimeKumaHeader", Text, "Uptime Kuma"),
        new("homepage.uptimekuma", "headerToggle", "homepageUptimeKumaHeaderToggle", Flag, true),
        new("homepage.uptimekuma", "compact", "homepageUptimeKumaCompact", Flag, true),
        new("homepage.uptimekuma", "showLatency", "homepageUptimeKumaShowLatency", Flag, true),
        new("homepage.uptimekuma", "refreshMs", "homepageUptimeKumaRefresh", Number, 60000),

        new("homepage.healthchecks", "url", "healthChecksURL", Text, "https://healthchecks.io/api/v1/checks/"),
        new("homepage.healthchecks", "tags", "healthChecksTags", Text, ""),
        new("homepage.healthchecks", "showDesc", "homepageHealthChecksShowDesc", Flag, false),
        new("homepage.healthchecks", "showTags", "homepageHealthChecksShowTags", Flag, false),
        new("homepage.healthchecks", "disableCertCheck", "healthChecksDisableCertCheck", Flag, false),
        new("homepage.healthchecks", "useCustomCertificate", "healthChecksUseCustomCertificate", Flag, false),
        new("homepage.healthchecks", "refreshMs", "homepageHealthChecksRefresh", Number, 60000),

        new("homepage.netdata", "url", "netdataURL", Text, ""),
        new("homepage.netdata", "disableCertCheck", "netdataDisableCertCheck", Flag, false),
        new("homepage.netdata", "useCustomCertificate", "netdataUseCustomCertificate", Flag, false),
        new("homepage.netdata", "refreshMs", "homepageNetdataRefresh", Number, 10000),
        new("homepage.netdata", "custom", "netdataCustom", JsonObject, "{}"),
        .. Enumerable.Range(1, 7).SelectMany(NetdataSlot),
    ];

    private static SecretRule[] MonitorSecrets() =>
    [
        new("homepage.uptimekuma.apiKey", "uptimeKumaToken"),
        new("homepage.healthchecks.apiKey", "healthChecksToken"),
    ];

    private static WidgetRule[] MonitorWidgets() =>
    [
        new("healthchecks", "homepageHealthChecksEnabled", "homepageHealthChecksAuth", new OrderKey("homepageOrderhealthchecks", 17)),
        new("netdata", "homepageNetdataEnabled", "homepageNetdataAuth", new OrderKey("homepageOrderNetdata", 25)),
        new("uptimekuma", "homepageUptimeKumaEnabled", "homepageUptimeKumaAuth", new OrderKey("homepageOrderUptimeKuma", 44)),
    ];

    /// <summary>Netdata chart slot <paramref name="n"/>: <c>netdata&lt;n&gt;Title</c> and so on, in section <c>homepage.netdata.chart&lt;n&gt;</c>.</summary>
    private static SettingRule[] NetdataSlot(int n) =>
    [
        new($"homepage.netdata.chart{n}", "enabled", $"netdata{n}Enabled", Flag, false),
        new($"homepage.netdata.chart{n}", "title", $"netdata{n}Title", Text, ""),
        new($"homepage.netdata.chart{n}", "chart", $"netdata{n}Chart", Text, ""),
        new($"homepage.netdata.chart{n}", "data", $"netdata{n}Data", Text, ""),
        new($"homepage.netdata.chart{n}", "colour", $"netdata{n}Colour", Text, ""),
        new($"homepage.netdata.chart{n}", "size", $"netdata{n}Size", Text, ""),
        new($"homepage.netdata.chart{n}", "sm", $"netdata{n}sm", Flag, true),
        new($"homepage.netdata.chart{n}", "md", $"netdata{n}md", Flag, true),
        new($"homepage.netdata.chart{n}", "lg", $"netdata{n}lg", Flag, true),
    ];
}
