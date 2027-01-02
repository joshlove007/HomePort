namespace HomePort.Import;

/// <summary>
/// Whether HomePort can read what's stored (<paramref name="json"/>) as <paramref name="section"/>. HomePort.Web has the classes that
/// say so. The import leaves a section that can't be read as it is.
/// </summary>
public delegate bool CanReadSettings(string section, string json);

/// <summary>
/// The ids of tabs that are docked, were, or may be, as HomePort.Web reads the docked apps. The import leaves those tabs as they are.
/// </summary>
public delegate Task<IReadOnlySet<int>> DockedTabs(HomePort.Data.HomePortDb db, CancellationToken cancellationToken);
