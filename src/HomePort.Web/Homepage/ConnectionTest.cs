using HomePort.Data;
using HomePort.Web.Components.Admin;
using Microsoft.AspNetCore.Components;

namespace HomePort.Web.Homepage;

/// <summary>
/// Whether Test connection on a widget's settings page says something about the widget on the homepage: only when the app
/// was really asked, with the settings that are still the saved ones. A page left open while somebody else saved, one with
/// unsaved changes, a refusal and a missing field don't count. Injected into the page, one per page.
/// </summary>
public sealed class ConnectionTest
{
    private readonly IServiceScopeFactory _scopes;
    private readonly NavigationManager _navigation;
    private Dictionary<string, string> _form = [];
    private Run? _run;

    internal ConnectionTest(IServiceScopeFactory scopes, NavigationManager navigation) => (_scopes, _navigation) = (scopes, navigation);

    /// <summary>Call it before the page reads the settings its form shows.</summary>
    internal async Task ReadingAsync() => _form = await PrintsAsync();

    /// <summary>
    /// Call it when a test starts, in the method that runs it: from here on, <see cref="UpstreamReads"/> notes whether that
    /// method asks an app anything.
    /// </summary>
    internal void Start(bool unsaved) => _run = new(unsaved, UpstreamReads.WatchHere());

    /// <summary>The test that started ended with <paramref name="ok"/>. True when it now decides the widget's status.</summary>
    internal async Task<bool> FinishAsync(bool ok)
    {
        if (Interlocked.Exchange(ref _run, null) is not { Unsaved: false, Flag.Asked: true })
        {
            return false;
        }

        var form = _form;
        var counts = false;
        await using var scope = _scopes.CreateAsyncScope();
        var health = scope.ServiceProvider.GetRequiredService<WidgetHealth>();
        foreach (var (type, print) in await PrintsAsync())
        {
            if (form.GetValueOrDefault(type) == print)
            {
                health.Tested(type, ok, print);
                counts = true;
            }
        }

        return counts;
    }

    /// <summary>The fingerprints of the widgets this page is for: Sonarr's is for its calendar and its queue.</summary>
    private async Task<Dictionary<string, string>> PrintsAsync()
    {
        await using var scope = _scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var page = "/" + _navigation.ToBaseRelativePath(_navigation.Uri).Split('?', '#')[0];
        var prints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var widget in services.GetRequiredService<HomepageWidgets>().All.Where(widget => WidgetSettingsLinks.SamePath(widget.Attribute.SettingsPage, page)))
        {
            if (await services.GetRequiredService<WidgetPrints>().ReadAsync(services.GetRequiredService<HomePortDb>(), widget.Type, CancellationToken.None) is { } print)
            {
                prints[widget.Type] = print;
            }
        }

        return prints;
    }

    private sealed record Run(bool Unsaved, UpstreamFlag Flag);
}
