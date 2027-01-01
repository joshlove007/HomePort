using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Sso.Plex;

/// <summary>Settings section <c>sso.plex</c> (docs/import.md; Organizr's <c>ssoPlex</c>).</summary>
internal sealed class PlexSsoSettings : ReadableWhenDamaged
{
    public const string Section = "sso.plex";

    /// <summary>Set the <c>mpt</c> cookie with the person's linked Plex token when they sign in, and let people link one.</summary>
    public bool Enabled { get; set; }

    /// <summary>Properties another version or the importer wrote, kept when this section is saved.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    /// <summary>Where a person's linked Plex token is kept in the secret store (the name docs/import.md uses).</summary>
    public static string TokenSecretName(int userId) => $"users.{userId.ToString(CultureInfo.InvariantCulture)}.plexToken";
}
