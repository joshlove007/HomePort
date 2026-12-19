using System.Text.Json;
using HomePort.Integrations;
using HomePort.Web.Homepage.Widgets.Arr;

namespace HomePort.Web.Homepage.Widgets.Upcoming;

/// <summary>
/// An app that Organizr shows in its calendar and that, like Sonarr, lists several servers by URL with an API key per
/// URL in the same place of the key list: CouchPotato and SickRage. Its section is <c>homepage.&lt;id&gt;</c>
/// (<see cref="ServerListSettings"/>), its key list the secret <c>homepage.&lt;id&gt;.token</c>.
/// </summary>
public abstract class KeyedCalendarApp
{
    /// <summary>The widget type, also the name its HTTP clients are registered under.</summary>
    public abstract string Id { get; }

    public abstract string Name { get; }

    /// <summary>Organizr's not_empty keys, named when the URL or the API key is missing.</summary>
    public abstract string UrlKey { get; }

    public abstract string TokenKey { get; }

    /// <summary>What the calendar holds, in words: "movies", "episodes".</summary>
    public abstract string Items { get; }

    /// <summary>An example URL for the settings page.</summary>
    public abstract string Placeholder { get; }

    /// <summary>Where the app shows its API key, for the settings page.</summary>
    public abstract string KeyHelp { get; }

    public string Section => $"homepage.{Id}";

    public string TokenSecret => $"homepage.{Id}.token";

    public string SettingsPage => $"/admin/homepage/{Id}";

    public abstract bool IsUsableKey(string? key);

    /// <summary>One server's calendar.</summary>
    public abstract Task<JsonAnswer> ReadCalendarAsync(IntegrationClients clients, IntegrationServer server, string key, CancellationToken cancellationToken);

    /// <summary>The events in one server's answer. Throws <see cref="JsonException"/> when it isn't the documented shape.</summary>
    internal abstract IEnumerable<CalendarEvent> Events(int server, JsonElement body);

    /// <summary>A cheap authenticated call for the connection test.</summary>
    public abstract Task<JsonAnswer> TestAsync(IntegrationClients clients, IntegrationServer server, string key, CancellationToken cancellationToken);
}
