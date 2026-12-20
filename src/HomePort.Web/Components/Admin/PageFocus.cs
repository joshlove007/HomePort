using Microsoft.JSInterop;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// Keyboard focus for a form or panel that opens in place on an admin page: into its first field once it's drawn, and
/// back to the button that opened it when it closes (Cancel, Done, Save). Call <see cref="Open"/>, <see cref="Move"/>
/// or <see cref="Return"/> where the page changes, and <see cref="ApplyAsync"/> after the render (AdminPage does that
/// for its pages). Script: <c>wwwroot/js/admin-focus.js</c>.
/// </summary>
internal sealed class PageFocus(IJSRuntime js)
{
    private (string Function, string? Selector)? _next;

    /// <summary>After the next render: remember what opened it and focus the first field in <paramref name="selector"/>.</summary>
    public void Open(string selector) => _next = ("open", selector);

    /// <summary>After the next render: focus <paramref name="selector"/> (or its first field), still remembering the opener.</summary>
    public void Move(string selector) => _next = ("move", selector);

    /// <summary>After the next render: back to the button that opened the form.</summary>
    public void Return() => _next = ("back", null);

    public async Task ApplyAsync()
    {
        if (_next is not { } next)
        {
            return;
        }

        _next = null;
        var (function, selector) = next;
        try
        {
            await js.InvokeVoidAsync($"HomePortFocus.{function}", selector);
        }
        catch (Exception e) when (e is JSException or JSDisconnectedException or TaskCanceledException or InvalidOperationException)
        {
            // Focus is a nicety: a page whose connection is gone, or that is still prerendering, just keeps its own.
        }
    }
}
