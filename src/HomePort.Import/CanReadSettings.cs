namespace HomePort.Import;

/// <summary>
/// Whether HomePort can read what's stored (<paramref name="json"/>) as <paramref name="section"/>. HomePort.Web has the classes that
/// say so. The import leaves a section that can't be read as it is.
/// </summary>
public delegate bool CanReadSettings(string section, string json);
