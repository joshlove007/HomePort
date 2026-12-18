using HomePort.Data;
using Microsoft.AspNetCore.Components;

namespace HomePort.Web.Homepage;

/// <summary>
/// Base of every homepage widget. The component itself is the card's static markup, rendered on the homepage with
/// <see cref="Card"/> set; <see cref="LoadAsync"/> is the card's data, served as JSON from
/// <c>/homepage/data/&lt;type&gt;</c> and fetched by homepage.js on the widget's refresh interval. Data is always
/// loaded on the server, so API keys never reach the browser: never put a secret in what <see cref="LoadAsync"/>
/// returns. The other members are optional hooks, called on a fresh instance outside rendering.
/// </summary>
public abstract class HomepageWidgetComponent : ComponentBase
{
    /// <summary>The card being rendered. Only set while rendering.</summary>
    [Parameter]
    [EditorRequired]
    public HomepageCard Card { get; set; } = default!;

    /// <summary>The card's data. Only called after the caller passed the item's gate.</summary>
    public abstract Task<object?> LoadAsync(HomepageWidgetContext context);

    /// <summary>
    /// Organizr's "not_empty" check: the name of the first required setting that's missing (for example
    /// <c>plexURL</c>), or null when the widget is set up. A widget that isn't set up isn't shown, and its routes
    /// answer 422 <c>"&lt;name&gt; was not supplied"</c>.
    /// </summary>
    public virtual Task<string?> MissingSettingAsync(HomepageWidgetContext context) => Task.FromResult<string?>(null);

    /// <summary>
    /// Artwork for <c>/api/v2/homepage/image?source=&lt;type&gt;</c>: the image's bytes, or null for the placeholder.
    /// The image proxy checks the gate, caches the result and only passes on real images.
    /// </summary>
    public virtual Task<byte[]?> LoadImageAsync(HomepageImageRequest request, HomepageWidgetContext context) => Task.FromResult<byte[]?>(null);

    /// <summary>Registers the widget's services, for example <c>builder.Services.AddIntegrationClient("plex")</c>.</summary>
    public virtual void AddServices(WebApplicationBuilder builder)
    {
    }

    /// <summary>Maps extra HomePort routes the widget needs.</summary>
    public virtual void MapEndpoints(IEndpointRouteBuilder app)
    {
    }

    /// <summary>Maps the widget's Organizr-compatible routes on the <c>/api/v2</c> group, for example <c>homepage/plex/streams</c>.</summary>
    public virtual void MapCompat(RouteGroupBuilder api)
    {
    }
}

/// <summary>A card on the homepage: which widget, its label, where its data comes from and how often (0 = once).</summary>
public sealed record HomepageCard(int ItemId, string Type, string Title, string DataUrl, int RefreshMs);

/// <summary>What <c>/api/v2/homepage/image</c> asked for. <see cref="Image"/> is the app's own reference (a Plex path, an item id).</summary>
public sealed record HomepageImageRequest(string Image, int Height, int Width, string? ImageType);

/// <summary>The request a widget hook runs for, after the gate passed.</summary>
public sealed class HomepageWidgetContext
{
    internal HomepageWidgetContext(HttpContext http, HomepageItem item, string settingsSection, int callerGroupId)
    {
        Http = http;
        Item = item;
        SettingsSection = settingsSection;
        CallerGroupId = callerGroupId;
    }

    public HttpContext Http { get; }

    /// <summary>The widget's row: enabled flag, order, required group.</summary>
    public HomepageItem Item { get; }

    /// <summary>The widget's settings section, for <c>SettingsStore</c>.</summary>
    public string SettingsSection { get; }

    /// <summary>The caller's group id (999 for guests); sub-blocks with their own group check compare against it.</summary>
    public int CallerGroupId { get; }

    public IServiceProvider Services => Http.RequestServices;

    public CancellationToken Aborted => Http.RequestAborted;

    /// <summary>The widget's settings class, from its section (a new <typeparamref name="T"/> when never saved).</summary>
    public Task<T> GetSettingsAsync<T>()
        where T : class, new() =>
        Services.GetRequiredService<SettingsStore>().GetAsync<T>(SettingsSection, Aborted);
}
