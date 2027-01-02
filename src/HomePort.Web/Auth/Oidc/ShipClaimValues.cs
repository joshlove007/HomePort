using HomePort.Web.Auth.ShipDirectory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// The one place that says which people a group mapping is about: what SHIP's <c>groups</c> claim sends for a group of its feed.
/// A name in the feed isn't that: the claim sends what SHIP's admin typed, which can be the group's path in the directory, and
/// a guess would show an Admin other people than those who get the level. SHIP's feed doesn't say it yet, so for now every
/// mapping that waits goes on waiting (<see cref="HeldMappings"/>).
/// </summary>
internal class ShipClaimValues
{
    /// <summary>Every text the claim sends for <paramref name="group"/>, or null when SHIP didn't say.</summary>
    public virtual IReadOnlyList<string>? Of(ShipGroup group) => null;
}
