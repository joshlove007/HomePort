using System.Globalization;
using HomePort.Data;

namespace HomePort.Web.Sso.Plex;

/// <summary>Settings section <c>sso.plex</c> (docs/import.md; Organizr's <c>ssoPlex</c>).</summary>
internal sealed class PlexSsoSettings : ReadableWhenDamaged
{
    public const string Section = "sso.plex";

    /// <summary>Set the <c>mpt</c> cookie with the person's linked Plex token when they sign in, and let people link one.</summary>
    public bool Enabled { get; set; }

    /// <summary>Where a person's linked Plex token is kept in the secret store (the name docs/import.md uses).</summary>
    public static string TokenSecretName(int userId) => $"users.{userId.ToString(CultureInfo.InvariantCulture)}.plexToken";
}
