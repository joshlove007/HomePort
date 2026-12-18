namespace HomePort.Web.Components.Admin;

/// <summary>
/// "An admin page saved something", within one connection (scoped, so one per circuit). Admin pages raise it after a
/// successful change (<see cref="AdminPage"/> does it for ChangeAsync); the widget panel on a settings page listens
/// so its "Needs setup" status follows the page's Save.
/// </summary>
internal sealed class AdminChanges
{
    public event Action<object>? Saved;

    /// <param name="sender">Who saved, so a listener can skip its own changes.</param>
    public void Raise(object sender) => Saved?.Invoke(sender);
}
