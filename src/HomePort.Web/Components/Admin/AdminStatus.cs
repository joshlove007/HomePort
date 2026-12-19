namespace HomePort.Web.Components.Admin;

/// <summary>
/// The admin pages' status words (<see cref="StatusBadge"/>): <see cref="Off"/> (not in use), <see cref="NeedsSetup"/>
/// (turned on, something is missing), <see cref="Ok"/> (on and working) and <see cref="Problem"/> (on and failing).
/// </summary>
public enum AdminStatus
{
    Off,
    NeedsSetup,
    Ok,
    Problem,
}
