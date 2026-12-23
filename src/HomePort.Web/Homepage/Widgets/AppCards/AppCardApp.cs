using HomePort.Integrations;

namespace HomePort.Web.Homepage.Widgets.AppCards;

/// <summary>One line of a card: a label and its value, and a link for a line that opens something (a feed's entry).</summary>
/// <param name="Published">When a feed's entry was published (shown in the viewer's own format), else null.</param>
internal sealed record AppCardLine(string Label, string Value, string? Link = null, DateTimeOffset? Published = null);

/// <summary>What the app said: how the call went, the card's lines and a short note under the title (a version, a home's name).</summary>
internal sealed record AppCardReading(UpstreamOutcome Outcome, IReadOnlyList<AppCardLine> Lines, string? Note = null)
{
    public static AppCardReading Failed(UpstreamOutcome outcome) => new(outcome, []);

    /// <summary>
    /// An answer that wasn't the app's data: refused (401, 403), down or busy for now (5xx, a proxy saying so, 429) or
    /// not the app. Down or busy is Unreachable, which the homepage retries.
    /// </summary>
    public static AppCardReading Failed(System.Net.HttpStatusCode status) =>
        Failed((int)status >= 500 || status == System.Net.HttpStatusCode.TooManyRequests ? UpstreamOutcome.Unreachable : Upstream.Failure(status));
}

/// <summary>What a card's <see cref="AppCardApp.Fetch"/> gets: the client factory, where the app is, the settings and the secret.</summary>
internal sealed record AppCardFetch(IntegrationClients Clients, IntegrationServer Server, AppCardSettings Settings, string? Secret, CancellationToken Cancel)
{
    public T Client<T>(string type) where T : class => Clients.Create<T>(type, Server);
}

/// <summary>
/// One of the simple app cards, as the shared card, feed, settings page and rules see it: its names, the secret it needs
/// (if any), what the settings page asks for, and how to read the app. Each widget declares one as its <c>App</c>.
/// </summary>
/// <param name="Type">The widget type, the HTTP client's name and the end of the settings section (<c>immich</c>).</param>
/// <param name="Title">The app's name as shown (<c>Immich</c>).</param>
/// <param name="UrlExample">A placeholder for the URL field.</param>
/// <param name="Fetch">Reads the app once. Throws when it can't be reached.</param>
/// <param name="SecretName">The token or key in the secret store, or null when the card needs none.</param>
/// <param name="SecretLabel">What that secret is called on the settings page (<c>API key</c>).</param>
/// <param name="SecretHelp">Where to find or make it, in the app.</param>
/// <param name="UrlLabel">The URL field's label.</param>
/// <param name="EntitiesHelp">For Home Assistant: the help under the list of entities; null hides the field.</param>
/// <param name="HasLimit">Whether the page asks how many entries to show (RSS).</param>
/// <param name="ServerOf">Where the app is, when that isn't the URL as a base address (a feed URL with a query).</param>
/// <param name="LinkToUrl">Whether "Open" goes to the URL when no link address is set (not for a feed, which is XML).</param>
internal sealed record AppCardApp(
    string Type,
    string Title,
    string UrlExample,
    Func<AppCardFetch, Task<AppCardReading>> Fetch,
    string? SecretName = null,
    string? SecretLabel = null,
    string? SecretHelp = null,
    string UrlLabel = "URL",
    string? EntitiesHelp = null,
    bool HasLimit = false,
    Func<AppCardSettings, IntegrationServer?>? ServerOf = null,
    bool LinkToUrl = true)
{
    public string Section => "homepage." + Type;

    public IntegrationServer? Server(AppCardSettings settings) => ServerOf is { } serverOf ? serverOf(settings) : settings.Server();
}
