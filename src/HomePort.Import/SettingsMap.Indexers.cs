namespace HomePort.Import;

// The indexer search widgets' keys (Jackett, Prowlarr) and OctoPrint's, spread into the lists in SettingsMap.cs.
// Methods, not fields: static fields in partial files initialise in an unspecified order.
public static partial class SettingsMap
{
    // Prowlarr: the lower-case keys are the ones Organizr reads (settings.md); its defaults file's capitalised
    // ProwlarrURL, ProwlarrToken and certificate keys stay in the unmapped bag (the token as an unmapped secret).
    private static SettingRule[] IndexerSettings() =>
    [
        new("homepage.jackett", "url", "jackettURL", Text, ""),
        new("homepage.jackett", "disableCertCheck", "jackettDisableCertCheck", Flag, false),
        new("homepage.jackett", "useCustomCertificate", "jackettUseCustomCertificate", Flag, false),
        new("homepage.jackett", "blackholeDownload", "homepageJackettBackholeDownload", Flag, false),

        new("homepage.prowlarr", "url", "prowlarrURL", Text, ""),
        new("homepage.prowlarr", "disableCertCheck", "prowlarrDisableCertCheck", Flag, false),
        new("homepage.prowlarr", "useCustomCertificate", "prowlarrUseCustomCertificate", Flag, false),
        new("homepage.prowlarr", "blackholeDownload", "homepageProwlarrBackholeDownload", Flag, false),

        new("homepage.octoprint", "url", "octoprintURL", Text, ""),
        new("homepage.octoprint", "header", "octoprintHeader", Text, "Octoprint"),
        new("homepage.octoprint", "headerToggle", "octoprintHeaderToggle", Flag, true),
        new("homepage.octoprint", "disableCertCheck", "octoprintDisableCertCheck", Flag, false),
        new("homepage.octoprint", "useCustomCertificate", "octoprintUseCustomCertificate", Flag, false),
        new("homepage.octoprint", "refreshMs", "homepageOctoprintRefresh", Number, 10000),
    ];

    private static SecretRule[] IndexerSecrets() =>
    [
        new("homepage.jackett.apiKey", "jackettToken"),
        new("homepage.prowlarr.apiKey", "prowlarrToken"),
        new("homepage.octoprint.apiKey", "octoprintToken"),
    ];

    private static WidgetRule[] IndexerWidgets() =>
    [
        new("octoprint", "homepageOctoprintEnabled", "homepageOctoprintAuth", new OrderKey("homepageOrderOctoprint", 28)),
        new("jackett", "homepageJackettEnabled", "homepageJackettAuth", new OrderKey("homepageOrderJackett", 31)),
        new("prowlarr", "homepageProwlarrEnabled", "homepageProwlarrAuth", new OrderKey("homepageOrderProwlarr", 43)),
    ];
}
