namespace HomePort.Web.Address;

/// <summary>
/// A settings section outside <see cref="AddressSettings"/> whose changes can also be tried until an Admin confirms them
/// from HomePort's address (<see cref="AddressChanges.TryAsync"/>). Register it as a singleton. While a change waits, the
/// feature's own page must not save the section: an undo puts back what was saved before the change.
/// </summary>
internal interface ITriedSetting
{
    /// <summary>The settings section's name.</summary>
    string Section { get; }

    /// <summary>
    /// Takes over the section: once after startup, and whenever its saved value changes or a change is undone. Use
    /// <paramref name="json"/> (null when nothing is saved) and don't read the database: an undo comes here first. Called
    /// again a moment later when it throws.
    /// </summary>
    Task ApplyAsync(string? json, CancellationToken cancellationToken);

    /// <summary>
    /// Why this request doesn't show that the waiting change to the section works, as <see cref="AddressEndpoints.Problem"/>'s
    /// codes, or null when it does.
    /// </summary>
    /// <param name="before">The section before the change; null when it wasn't saved.</param>
    string? Problem(HttpContext http, string? before) => null;
}

/// <summary>What a <see cref="ITriedSetting"/> section held before the waiting change; null when it wasn't saved.</summary>
internal sealed class SectionBefore
{
    public string Section { get; set; } = string.Empty;

    public string? Json { get; set; }
}
