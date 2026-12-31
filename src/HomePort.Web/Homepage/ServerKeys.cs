using System.Globalization;
using HomePort.Data;
using HomePort.Integrations;

namespace HomePort.Web.Homepage;

/// <summary>
/// The keys of a widget with several servers, as its settings page sends them (<c>ServerRows</c>): one per URL, comma
/// separated, where <c>***Secure***@1.version</c> stands for the stored key of the second saved server. So one server can be
/// added, changed or removed without typing the others' keys again, and the page never has a stored key. The version
/// (<see cref="SecretStore.VersionAsync"/>) is that of the keys the page was opened with: a place means another server once
/// they were saved again, and the same URL can be there more than once.
/// </summary>
internal static class ServerKeys
{
    public const string NoComma = "With several servers, a key or password can't have a comma in it.";

    public const string MissingUrl = "Enter the URL of each server you typed a key or password for.";

    public const string ChangedElsewhere = "These servers were changed somewhere else in the meantime. Reload the page and try again.";

    /// <summary>What stands for the key of the saved server at <paramref name="place"/>, counted from 0 with empty places.</summary>
    public static string Kept(int place, string? version) => string.Create(CultureInfo.InvariantCulture, $"{SecretStore.Masked}@{place}.{version}");

    /// <summary>Whether <paramref name="keys"/> keeps some servers' stored keys. The mask alone keeps the whole stored value, which isn't this.</summary>
    public static bool KeepsSome(string? keys) => keys is not null && keys.Split(',').Any(key => Place(key) is not null);

    /// <summary>What's wrong with the lists as the page sent them, before empty places are left out: they no longer pair. Null when nothing is.</summary>
    public static string? Problem(string? urls, string? keys)
    {
        var places = (urls ?? string.Empty).Split(',');
        if (SecretStore.KeepsStored(keys) || places.Length == 1)
        {
            return null;
        }

        var typed = keys.Split(',');
        return typed.Length > places.Length ? NoComma
            : typed.Where((key, i) => !string.IsNullOrWhiteSpace(key) && string.IsNullOrWhiteSpace(places[i])).Any() ? MissingUrl
            : null;
    }

    /// <summary>
    /// <paramref name="keys"/> with the stored keys filled in, or null and why not (<paramref name="reenter"/> when one has to be
    /// typed again): a stored key only goes to the very server it was saved for (normalized URLs), with at least as strict a
    /// certificate check.
    /// </summary>
    /// <param name="savedUrls">The saved URLs as stored, with their empty places.</param>
    /// <param name="savedKeys">The stored keys, each at its server's place in <paramref name="savedUrls"/>.</param>
    /// <param name="version">The stored keys' version, read after them.</param>
    public static (string? Keys, string Problem) Fill(
        string keys, IReadOnlyList<string> urls, string? savedUrls, IReadOnlyList<string?> savedKeys, string? version, bool weakerCheck, string reenter)
    {
        var typed = keys.Split(',');
        if (weakerCheck || typed.Length != urls.Count)
        {
            return (null, reenter);
        }

        var saved = (savedUrls ?? string.Empty).Split(',');
        for (var i = 0; i < typed.Length; i++)
        {
            if (Place(typed[i]) is not { } kept)
            {
                continue;
            }

            if (kept.Version != version)
            {
                return (null, ChangedElsewhere);
            }

            if (kept.Place >= saved.Length || !SameServer(urls[i], saved[kept.Place]))
            {
                return (null, reenter);
            }

            var key = savedKeys.ElementAtOrDefault(kept.Place) ?? string.Empty;
            if (typed.Length > 1 && key.Contains(','))
            {
                // A Pi-hole password may have a comma, but only while it's the only one.
                return (null, NoComma);
            }

            typed[i] = key;
        }

        return (string.Join(',', typed), string.Empty);
    }

    /// <summary>
    /// The keys of a widget that leaves empty places out of its URLs before it pairs them, each moved to its server's place in
    /// <paramref name="savedUrls"/> as stored.
    /// </summary>
    public static IReadOnlyList<string?> AtPlaces(string? savedUrls, IReadOnlyList<string?> keys)
    {
        var next = 0;
        return [.. (savedUrls ?? string.Empty).Split(',').Select(url => string.IsNullOrWhiteSpace(url) ? null : keys.ElementAtOrDefault(next++))];
    }

    private static (int Place, string Version)? Place(string key)
    {
        key = key.Trim();
        if (!key.StartsWith(SecretStore.Masked + "@", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = key[(SecretStore.Masked.Length + 1)..].Split('.', 2);
        return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var place) ? (place, parts.ElementAtOrDefault(1) ?? string.Empty) : null;
    }

    private static bool SameServer(string url, string saved) =>
        IntegrationServer.TryNormalize(url, out var next) && IntegrationServer.TryNormalize(saved, out var before) &&
        string.Equals(next.AbsoluteUri, before.AbsoluteUri, StringComparison.Ordinal);
}
