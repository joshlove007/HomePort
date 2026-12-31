using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;

namespace HomePort.Web.Homepage;

/// <summary>
/// The keys of a widget with several servers, as its settings page sends them (<c>ServerRows</c>): one per URL, comma
/// separated, where <c>***Secure***@1</c> stands for the stored key of the second saved server. So one server can be added,
/// changed or removed without typing the others' keys again, and the page never has a stored key.
/// </summary>
internal static class ServerKeys
{
    /// <summary>What stands for the key of the saved server at <paramref name="place"/>, counted from 0.</summary>
    public static string Kept(int place) => $"{SecretStore.Masked}@{place.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Whether <paramref name="keys"/> keeps some servers' stored keys. The mask alone keeps the whole stored value, which isn't this.</summary>
    public static bool KeepsSome(string? keys) => keys is not null && keys.Split(',').Any(key => Place(key) is not null);

    /// <summary>
    /// <paramref name="keys"/> with the stored keys filled in, or null when one has to be typed again: a stored key only goes to
    /// the very server it was saved for (normalized URLs), with at least as strict a certificate check.
    /// </summary>
    /// <param name="savedKeys">The stored keys, each at its server's place in <paramref name="savedUrls"/>.</param>
    public static string? Fill(string keys, IReadOnlyList<string> urls, IReadOnlyList<string> savedUrls, IReadOnlyList<string?> savedKeys, bool weakerCheck)
    {
        var typed = keys.Split(',');
        if (weakerCheck || typed.Length != urls.Count)
        {
            return null;
        }

        for (var i = 0; i < typed.Length; i++)
        {
            if (Place(typed[i]) is not { } place)
            {
                continue;
            }

            if (place >= savedUrls.Count || !SameServer(urls[i], savedUrls[place]))
            {
                return null;
            }

            var key = place < savedKeys.Count ? savedKeys[place] ?? string.Empty : string.Empty;
            if (typed.Length > 1 && key.Contains(','))
            {
                // A Pi-hole password may have a comma, but only while it's the only one.
                return null;
            }

            typed[i] = key;
        }

        return string.Join(',', typed);
    }

    private static int? Place(string key)
    {
        key = key.Trim();
        return key.StartsWith(SecretStore.Masked + "@", StringComparison.Ordinal) &&
            int.TryParse(key.AsSpan(SecretStore.Masked.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var place) ? place : null;
    }

    private static bool SameServer(string url, string saved) =>
        IntegrationServer.TryNormalize(url, out var next) && IntegrationServer.TryNormalize(saved, out var before) &&
        string.Equals(next.AbsoluteUri, before.AbsoluteUri, StringComparison.Ordinal);
}
