using HomePort.Data;

namespace HomePort.Web.Sso;

/// <summary>
/// Settings for signing people in to another app once they're signed in to HomePort. They don't decide who signs in here, so an Admin may
/// also repair them by key (<see cref="Backups.SettingsCheck.NeedsItsPage"/>), and not only with the whole form of their page.
/// </summary>
internal abstract class AppSignOnSettings : ReadableWhenDamaged;
