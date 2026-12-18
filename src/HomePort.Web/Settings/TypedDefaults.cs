using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Tabs;

namespace HomePort.Web.Settings;

/// <summary>
/// The defaults HomePort runs with for settings sections that have a typed settings class: a property nobody saved
/// takes the class's default, which isn't always Organizr's (the sign-in layout, for example). The config routes report
/// and compare against these, so a config read and saved back changes nothing. Sections without a class yet fall back
/// to Organizr's default in <see cref="Import.SettingsMap"/>.
/// </summary>
internal static class TypedDefaults
{
    private static readonly Dictionary<string, JsonObject> Sections = Build();

    /// <summary>The class default for <paramref name="property"/> of <paramref name="section"/>, or null when there's none (or it's null).</summary>
    public static JsonNode? Property(string section, string property) =>
        Sections.TryGetValue(section, out var defaults) && defaults[property] is { } value ? value.DeepClone() : null;

    private static Dictionary<string, JsonObject> Build()
    {
        var sections = new Dictionary<string, JsonObject>(StringComparer.Ordinal)
        {
            [LdapSettings.Section] = Serialize(new LdapSettings()),
            [SigninSettings.Section] = Serialize(new SigninSettings()),
            [OidcSettings.Section] = Serialize(new OidcSettings()),
            [PortalSettings.Section] = Serialize(new PortalSettings()),
            [CompatSettings.Section] = Serialize(new CompatSettings()),
        };
        foreach (var preset in OidcPresets.All)
        {
            sections[OidcProviderSettings.SectionFor(preset.Id)] = Serialize(new OidcProviderSettings());
        }

        return sections;
    }

    // The same serializer settings as SettingsStore, so property names and shapes are the stored ones.
    private static JsonObject Serialize<T>(T value) => JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web)!.AsObject();
}
