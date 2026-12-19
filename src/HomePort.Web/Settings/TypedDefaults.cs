using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Integrations.Ombi;
using HomePort.Integrations.AdGuard;
using HomePort.Integrations.Pihole;
using HomePort.Integrations.QBittorrent;
using HomePort.Integrations.Seerr;
using HomePort.Integrations.Deluge;
using HomePort.Integrations.JDownloader;
using HomePort.Integrations.Nzbget;
using HomePort.Integrations.RTorrent;
using HomePort.Integrations.Sabnzbd;
using HomePort.Integrations.Transmission;
using HomePort.Integrations.UTorrent;
using HomePort.Integrations.HealthChecks;
using HomePort.Integrations.Indexers;
using HomePort.Integrations.OctoPrint;
using HomePort.Integrations.Netdata;
using HomePort.Integrations.Tautulli;
using HomePort.Integrations.UniFi;
using HomePort.Integrations.UptimeKuma;
using HomePort.Integrations.Monitorr;
using HomePort.Integrations.OpenMeteo;
using HomePort.Integrations.PromPage;
using HomePort.Integrations.Stripe;
using HomePort.Web.Homepage.Widgets.CustomHtml;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Homepage.Widgets.Speedtest;
using HomePort.Web.Plugins.Speedtest;
using HomePort.Web.Sso.Jellyfin;
using HomePort.Web.Sso.Seerr;
using HomePort.Web.Tabs;
// The Speedtest plugin (section speedtest) and the Speedtest widget (homepage.speedtest) both call theirs SpeedtestSettings.
using SpeedtestWidgetSettings = HomePort.Integrations.Speedtest.SpeedtestSettings;

namespace HomePort.Web.Settings;

/// <summary>
/// The defaults HomePort runs with for settings sections that have a typed settings class: a property nobody saved
/// takes the class's default, which isn't always Organizr's (the sign-in layout, for example). The config routes report
/// and compare against these, so a config read and saved back changes nothing. Sections without a class yet fall back
/// to Organizr's default in <see cref="Import.SettingsMap"/>.
/// </summary>
internal static class TypedDefaults
{
    private static readonly Dictionary<string, (Type Type, JsonObject Defaults)> Sections = Build();

    /// <summary>The class default for <paramref name="property"/> of <paramref name="section"/>, or null when there's none (or it's null).</summary>
    public static JsonNode? Property(string section, string property) =>
        Sections.TryGetValue(section, out var typed) && typed.Defaults[property] is { } value ? value.DeepClone() : null;

    /// <summary>Whether the class keeps <paramref name="property"/> as a nullable number, where null means "not set" (not zero, not the default).</summary>
    public static bool IsNullableNumber(string section, string property) =>
        Sections.TryGetValue(section, out var typed) &&
        typed.Type.GetProperties().FirstOrDefault(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name) == property) is { } info &&
        Nullable.GetUnderlyingType(info.PropertyType) is { } inner && (inner == typeof(int) || inner == typeof(long));

    private static Dictionary<string, (Type, JsonObject)> Build()
    {
        var sections = new Dictionary<string, (Type, JsonObject)>(StringComparer.Ordinal)
        {
            [LdapSettings.Section] = Typed(new LdapSettings()),
            [SigninSettings.Section] = Typed(new SigninSettings()),
            [OidcSettings.Section] = Typed(new OidcSettings()),
            [PortalSettings.Section] = Typed(new PortalSettings()),
            [CompatSettings.Section] = Typed(new CompatSettings()),
            [SpeedtestSettings.Section] = Typed(new SpeedtestSettings()),
            [SpeedtestWidget.SettingsSection] = Typed(new SpeedtestWidgetSettings()),
            [QBittorrentSettings.Section] = Typed(new QBittorrentSettings()),
            [UnifiSettings.Section] = Typed(new UnifiSettings()),
            [SabnzbdSettings.Section] = Typed(new SabnzbdSettings()),
            [NzbgetSettings.Section] = Typed(new NzbgetSettings()),
            [TransmissionSettings.Section] = Typed(new TransmissionSettings()),
            [DelugeSettings.Section] = Typed(new DelugeSettings()),
            [RTorrentSettings.Section] = Typed(new RTorrentSettings()),
            [UTorrentSettings.Section] = Typed(new UTorrentSettings()),
            [JDownloaderSettings.Section] = Typed(new JDownloaderSettings()),
            [TautulliSettings.Section] = Typed(new TautulliSettings()),
            [PiholeSettings.Section] = Typed(new PiholeSettings()),
            [AdGuardSettings.Section] = Typed(new AdGuardSettings()),
            [JellyfinSsoSettings.Section] = Typed(new JellyfinSsoSettings()),
            [SeerrSsoSettings.Section] = Typed(new SeerrSsoSettings()),
            [OmbiSettings.Section] = Typed(new OmbiSettings()),
            [OverseerrSettings.Section] = Typed(new OverseerrSettings()),
        };
        foreach (var preset in OidcPresets.All)
        {
            sections[OidcProviderSettings.SectionFor(preset.Id)] = Typed(new OidcProviderSettings());
        }

        sections[UptimeKumaSettings.Section] = Typed(new UptimeKumaSettings());
        sections[HealthChecksSettings.Section] = Typed(new HealthChecksSettings());
        sections[NetdataSettings.Section] = Typed(new NetdataSettings());
        sections[MonitorrSettings.Section] = Typed(new MonitorrSettings());
        sections[PromPageSettings.Section] = Typed(new PromPageSettings());
        sections[WeatherSettings.Section] = Typed(new WeatherSettings());
        sections[DonateSettings.Section] = Typed(new DonateSettings());
        for (var block = 1; block <= CustomHtmlSettings.Blocks; block++)
        {
            sections[CustomHtmlSettings.SectionFor(block)] = Typed(new CustomHtmlSettings());
        }
        sections["homepage.jackett"] = Typed(new IndexerSettings());
        sections["homepage.prowlarr"] = Typed(new IndexerSettings());
        sections[OctoPrintSettings.Section] = Typed(new OctoPrintSettings());
        sections[Plugins.Chat.ChatSettings.Section] = Typed(new Plugins.Chat.ChatSettings());
        sections[Plugins.HealthChecks.HealthChecksPluginSettings.Section] = Typed(new Plugins.HealthChecks.HealthChecksPluginSettings());
        sections[Plugins.Invites.InvitesSettings.Section] = Typed(new Plugins.Invites.InvitesSettings());
        sections[Plugins.ShuckStop.ShuckStopSettings.Section] = Typed(new Plugins.ShuckStop.ShuckStopSettings());
        for (var slot = 1; slot <= NetdataChartSettings.Slots; slot++)
        {
            sections[NetdataChartSettings.SectionFor(slot)] = Typed(new NetdataChartSettings());
        }

        return sections;
    }

    // The same serializer settings as SettingsStore, so property names and shapes are the stored ones.
    private static (Type, JsonObject) Typed<T>(T value) => (typeof(T), JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web)!.AsObject());
}
