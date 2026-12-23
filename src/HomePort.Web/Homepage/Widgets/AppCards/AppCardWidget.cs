using HomePort.Integrations;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HomePort.Web.Homepage.Widgets.AppCards;

/// <summary>
/// What the app cards have in common: the card's data, the "not set up" check and the HTTP client. Each widget names
/// its <see cref="AppCardApp"/> (<see cref="AppCard"/>) and renders an <c>AppCardMarkup</c>.
/// </summary>
public abstract class AppCardWidget : HomepageWidgetComponent
{
    internal abstract AppCardApp AppCard { get; }

    public override async Task<object?> LoadAsync(HomepageWidgetContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (settings, reading) = await AppCardFeed.LoadSavedAsync(AppCard, context);
        return View(AppCard, settings, reading);
    }

    /// <summary>The URL, and the secret when the card needs one.</summary>
    public override async Task<string?> MissingSettingAsync(HomepageWidgetContext context)
    {
        var (settings, secret) = await AppCardFeed.ReadSavedAsync(AppCard, context);
        return AppCard.Server(settings) is null ? "url"
            : AppCard.SecretName is not null && string.IsNullOrEmpty(secret) ? AppCard.SecretLabel ?? "secret"
            : null;
    }

    public override void AddServices(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddIntegrationClient(AppCard.Type);
        builder.Services.TryAddSingleton<AppCardCache>();
    }

    /// <summary>
    /// The card's JSON. No answer at all is thrown, so the card shows the homepage's own "can't reach" with Retry; a
    /// refused secret or an answer that isn't the app's is a <c>failure</c> the homepage words itself. Never the secret,
    /// and never the address HomePort reads unless it's also the link.
    /// </summary>
    internal static object View(AppCardApp app, AppCardSettings settings, AppCardReading reading)
    {
        switch (reading.Outcome)
        {
            case UpstreamOutcome.Unreachable:
                throw new HttpRequestException($"{app.Title} couldn't be reached.");
            case UpstreamOutcome.Refused:
                return new { failure = HomepageCardFailure.Credentials };
            case UpstreamOutcome.BadAnswer:
                return new { failure = HomepageCardFailure.Settings };
        }

        return new
        {
            title = string.IsNullOrWhiteSpace(settings.Header) ? app.Title : settings.Header.Trim(),
            showTitle = settings.HeaderToggle,
            note = reading.Note,
            lines = reading.Lines.Select(line => new { label = line.Label, value = line.Value, link = line.Link, published = line.Published }),
            empty = reading.Lines.Count == 0,
            open = settings.ShowLink ? Link(app, settings) : null,
        };
    }

    // Where "Open" goes: the link address, else (for most apps) the URL. Only http(s).
    private static string? Link(AppCardApp app, AppCardSettings settings)
    {
        if (settings.LinkUrl.Trim().Length > 0)
        {
            return AppCardSettings.BrowserLink(settings.LinkUrl);
        }

        // Through BrowserLink too: a URL with user info (user:password@host) is never handed to the browser.
        return app.LinkToUrl && IntegrationServer.TryNormalize(settings.Url, out var uri) ? AppCardSettings.BrowserLink(uri.AbsoluteUri) : null;
    }
}
