namespace HomePort.Import;

// The custom HTML blocks, Weather & Air, Monitorr, PromPage, Donate and Misc keys, spread into the lists in
// SettingsMap.cs. Methods, not fields: static fields in partial files initialise in an unspecified order.
public static partial class SettingsMap
{
    // customhtml01..08's default positions (settings.md): 1, 2, then 32 to 37.
    private static int CustomHtmlOrder(int n) => n <= 2 ? n : n + 29;

    private static SettingRule[] ExtraSettings() =>
    [
        .. Enumerable.Range(1, 8).Select(n => new SettingRule($"homepage.customhtml{n:00}", "html", $"customHTML{n:00}", Text, "")),

        new("homepage.weather", "latitude", "homepageWeatherAndAirLatitude", Text, ""),
        new("homepage.weather", "longitude", "homepageWeatherAndAirLongitude", Text, ""),
        new("homepage.weather", "units", "homepageWeatherAndAirUnits", Text, "imperial"),
        new("homepage.weather", "weatherEnabled", "homepageWeatherAndAirWeatherEnabled", Flag, false),
        new("homepage.weather", "airQualityEnabled", "homepageWeatherAndAirAirQualityEnabled", Flag, false),
        new("homepage.weather", "pollenEnabled", "homepageWeatherAndAirPollenEnabled", Flag, false),
        new("homepage.weather", "header", "homepageWeatherAndAirWeatherHeader", Text, ""),
        new("homepage.weather", "headerToggle", "homepageWeatherAndAirWeatherHeaderToggle", Flag, false),
        new("homepage.weather", "refreshMs", "homepageWeatherAndAirRefresh", Number, 3600000),

        new("homepage.monitorr", "url", "monitorrURL", Text, ""),
        new("homepage.monitorr", "header", "monitorrHeader", Text, "Monitorr"),
        new("homepage.monitorr", "headerToggle", "monitorrHeaderToggle", Flag, true),
        new("homepage.monitorr", "compact", "monitorrCompact", Flag, false),
        new("homepage.monitorr", "disableCertCheck", "monitorrDisableCertCheck", Flag, false),
        new("homepage.monitorr", "useCustomCertificate", "monitorrUseCustomCertificate", Flag, false),
        new("homepage.monitorr", "refreshMs", "homepageMonitorrRefresh", Number, 60000),

        new("homepage.prompage", "url", "promPageURL", Text, ""),
        new("homepage.prompage", "header", "homepagePromPageHeader", Text, "Status Page"),
        new("homepage.prompage", "headerToggle", "homepagePromPageHeaderToggle", Flag, true),
        new("homepage.prompage", "compact", "homepagePromPageCompact", Flag, true),
        new("homepage.prompage", "showUptime", "homepagePromPageShowUptime", Flag, true),
        new("homepage.prompage", "refreshMs", "homepagePromPageRefresh", Number, 60000),

        new("homepage.donate", "productId", "homepageDonateProductID", Text, ""),
        new("homepage.donate", "heading", "homepageDonateCustomizeHeading", Text, null),
        new("homepage.donate", "description", "homepageDonateCustomizeDescription", Text, null),
        new("homepage.donate", "minimum", "homepageDonateMinimum", Number, 100),
        new("homepage.donate", "showUserHistory", "homepageDonateShowUserHistory", Flag, false),
    ];

    private static SecretRule[] ExtraSecrets() =>
    [
        new("homepage.prompage.token", "promPageToken"),
        new("homepage.donate.secretKey", "homepageDonateSecretToken"),
        new("homepage.donate.publicKey", "homepageDonatePublicToken"),
        new("homepage.misc.youtubeApiKey", "youtubeAPI"),
    ];

    private static WidgetRule[] ExtraWidgets() =>
    [
        .. Enumerable.Range(1, 8).Select(n => new WidgetRule($"customhtml{n:00}", $"homepageCustomHTML{n:00}Enabled", $"homepageCustomHTML{n:00}Auth",
            new OrderKey($"homepageOrdercustomhtml{n:00}", CustomHtmlOrder(n)))),
        new("weather", "homepageWeatherAndAirEnabled", "homepageWeatherAndAirAuth", new OrderKey("homepageOrderWeatherAndAir", 23)),
        new("monitorr", "homepageMonitorrEnabled", "homepageMonitorrAuth", new OrderKey("homepageOrderMonitorr", 22)),
        // Organizr has no group key for PromPage (its route only checks the switch, so everyone sees it); this one is
        // HomePort's, and a left-out key means everyone, as in Organizr.
        new("prompage", "homepagePromPageEnabled", "homepagePromPageAuth", new OrderKey("homepageOrderPromPage", 45)) { DefaultGroupId = OwnWaters.Identity.GroupLevels.Guest },
        new("donate", "homepageDonateEnabled", "homepageDonateAuth", new OrderKey("homepageOrderDonate", 41)) { DefaultGroupId = OwnWaters.Identity.GroupLevels.Guest },
    ];
}
