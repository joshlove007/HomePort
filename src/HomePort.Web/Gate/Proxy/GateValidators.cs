using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using Microsoft.Net.Http.Headers;

namespace HomePort.Web.Gate.Proxy;

/// <summary>
/// Keeps a browser's stored copy of a page from outliving a change of the app's "Showing inside HomePort" settings. A
/// <c>304</c> carries no policy of its own (the gate never adds one to it), so the browser would keep the stored page's
/// old <c>frame-ancestors</c>. For apps with a framing choice every <c>ETag</c> gets a tag of the settings
/// (<c>"abc"</c> becomes <c>"abc-hpf1a2b3c4d"</c>), removed again on the way in when it still matches, and
/// <c>Last-Modified</c> is dropped (a date can't carry the tag). A validator from other settings, or from before the
/// choice, never reaches the app, which then answers with the whole page.
/// </summary>
internal static class GateValidators
{
    private const string Marker = "-hpf";
    private const int TagLength = 8;

    internal static bool HasGateTag(System.Net.Http.Headers.HttpRequestHeaders headers) =>
        new[] { HeaderNames.IfNoneMatch, HeaderNames.IfRange, HeaderNames.IfMatch }.Any(name =>
            headers.TryGetValues(name, out var values) && values.Any(value => value.Contains(Marker, StringComparison.Ordinal)));

    /// <summary>The tag for these settings, or null when the gate doesn't rewrite the app's framing (nothing to tag).</summary>
    public static string? Tag(GateFraming framing, string? portalOrigin, IReadOnlyList<string> extraOrigins)
    {
        if (framing == GateFraming.AppDecides || portalOrigin is null)
        {
            return null;
        }

        var text = string.Join('\n', [((int)framing).ToString(CultureInfo.InvariantCulture), portalOrigin, .. extraOrigins]);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..TagLength];
    }

    /// <summary>On the way back: tags the <c>ETag</c> (an unreadable one is dropped) and drops <c>Last-Modified</c>.</summary>
    public static void TagResponse(IHeaderDictionary headers, string? tag)
    {
        if (tag is null)
        {
            return;
        }

        headers.Remove(HeaderNames.LastModified);
        if (headers.ETag.Count == 0)
        {
            return;
        }

        if (headers.ETag is [{ } etag] && Parse(etag) is [var single] && single != "*")
        {
            headers.ETag = Mark(single, tag);
        }
        else
        {
            headers.Remove(HeaderNames.ETag);
        }
    }

    /// <summary>
    /// On the way in: <c>If-None-Match</c> and <c>If-Range</c> keep only the entity tags issued under <paramref name="tag"/>
    /// (untagged again; with no tag, only untagged ones), dates are dropped while a tag applies, and <c>If-Match</c>
    /// loses any tag (it compares the app's content, which the settings don't change). Without a tag only the gate's own
    /// tags are taken out: anything else, unreadable values included, reaches the app as the browser sent it. An
    /// <c>If-Range</c> that can't be kept takes <c>Range</c> with it, so the app sends the whole page instead of a part
    /// that may not fit the browser's copy. All of this is for reading (<c>GET</c>, <c>HEAD</c>): on any other method a
    /// validator is a condition on a change, so nothing is dropped and only the gate's tags come off (the app compares its
    /// own entity tags, which the framing settings don't change).
    /// </summary>
    public static void CleanRequest(System.Net.Http.Headers.HttpRequestHeaders headers, string? tag, string method)
    {
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            UntagHeader(headers, HeaderNames.IfNoneMatch);
            UntagHeader(headers, HeaderNames.IfRange);
            UntagHeader(headers, HeaderNames.IfMatch);
            return;
        }

        if (headers.TryGetValues(HeaderNames.IfNoneMatch, out var noneMatch))
        {
            var value = string.Join(", ", noneMatch);
            var tags = Parse(value);
            if (tag is not null || tags?.Any(entity => entity != "*" && TagOf(entity) is not null) == true)
            {
                Replace(headers, HeaderNames.IfNoneMatch, Keep(value, tag));
            }
        }

        if (headers.TryGetValues(HeaderNames.IfRange, out var ifRange))
        {
            var value = string.Join(", ", ifRange).Trim();
            // A date (or anything unreadable) can't say which settings the stored copy had.
            var kept = Parse(value) is [var single] && single != "*" ? Keep(value, tag) : tag is null ? value : null;
            if (kept is null)
            {
                headers.Remove(HeaderNames.IfRange);
                headers.Remove(HeaderNames.Range);
            }
            else if (kept != value)
            {
                Replace(headers, HeaderNames.IfRange, kept);
            }
        }

        if (tag is not null)
        {
            headers.Remove(HeaderNames.IfModifiedSince);
        }

        UntagHeader(headers, HeaderNames.IfMatch);
    }

    /// <summary>Takes the gate's tag off every entity tag in the header <paramref name="name"/>; anything else stays as sent.</summary>
    private static void UntagHeader(System.Net.Http.Headers.HttpRequestHeaders headers, string name)
    {
        if (headers.TryGetValues(name, out var values) && Parse(string.Join(", ", values)) is { } tags &&
            tags.Any(entity => entity != "*" && TagOf(entity) is not null))
        {
            Replace(headers, name, string.Join(", ", tags.Select(Untag)));
        }
    }

    private static string? Keep(string value, string? tag)
    {
        if (Parse(value) is not { } tags)
        {
            return null;
        }

        var kept = new List<string>();
        foreach (var entity in tags)
        {
            if (entity == "*")
            {
                kept.Add(entity);
            }
            else if (TagOf(entity) == tag)
            {
                kept.Add(Untag(entity));
            }
        }

        return kept.Count == 0 ? null : string.Join(", ", kept);
    }

    private static void Replace(System.Net.Http.Headers.HttpRequestHeaders headers, string name, string? value)
    {
        headers.Remove(name);
        if (value is not null)
        {
            headers.TryAddWithoutValidation(name, value);
        }
    }

    /// <summary><c>"abc"</c> to <c>"abc-hpf&lt;tag&gt;"</c>, <c>W/</c> kept.</summary>
    internal static string Mark(string entity, string tag) => entity[..^1] + Marker + tag + "\"";

    /// <summary>The settings tag an entity tag carries, or null.</summary>
    private static string? TagOf(string entity)
    {
        var opaque = entity[(entity.IndexOf('"', StringComparison.Ordinal) + 1)..^1];
        var at = opaque.Length - TagLength - Marker.Length;
        return at >= 0 && opaque.AsSpan(at, Marker.Length).SequenceEqual(Marker) && opaque[(at + Marker.Length)..].All(char.IsAsciiHexDigitLower)
            ? opaque[(at + Marker.Length)..]
            : null;
    }

    private static string Untag(string entity) =>
        entity == "*" || TagOf(entity) is null ? entity : entity[..^(Marker.Length + TagLength + 1)] + "\"";

    /// <summary>
    /// An entity-tag list (<c>"a", W/"b"</c>, or <c>*</c>) as its tags, or null when it isn't one. Commas may appear
    /// inside a tag, so it is read character by character.
    /// </summary>
    internal static List<string>? Parse(string value)
    {
        var tags = new List<string>();
        var i = 0;
        while (true)
        {
            while (i < value.Length && (value[i] is ' ' or '\t' or ','))
            {
                i++;
            }

            if (i == value.Length)
            {
                return tags.Count > 0 ? tags : null;
            }

            if (value[i] == '*')
            {
                tags.Add("*");
                i++;
                continue;
            }

            var start = i;
            if (string.CompareOrdinal(value, i, "W/", 0, 2) == 0)
            {
                i += 2;
            }

            if (i >= value.Length || value[i] != '"')
            {
                return null;
            }

            var end = value.IndexOf('"', i + 1);
            if (end < 0 || value.AsSpan(i + 1, end - i - 1).ContainsAnyExcept(EntityChars))
            {
                return null;
            }

            tags.Add(value[start..(end + 1)]);
            i = end + 1;
        }
    }

    // etagc: %x21 / %x23-7E / obs-text (anything but controls, space and the quote).
    private static readonly System.Buffers.SearchValues<char> EntityChars = System.Buffers.SearchValues.Create(
        [.. Enumerable.Range(0x21, 0x7E - 0x20).Select(c => (char)c).Where(c => c != '"'), .. Enumerable.Range(0x80, 0x80).Select(c => (char)c)]);
}
