using System.Globalization;
using HomePort.Web.Gate;

namespace HomePort.Web.Certificates;

/// <summary>The names in certificates: DNS names, lower case, in <c>xn--</c> form, <c>*</c> only as the whole first label.</summary>
internal static class CertificateNames
{
    /// <summary>The most names a signing request may ask for.</summary>
    public const int MaxRequested = 100;

    public const int MaxIdLength = 63;

    /// <summary>A certificate's id: letters, digits and dashes, not starting with a dash.</summary>
    public static bool IsId(string? id) =>
        id is { Length: > 0 and <= MaxIdLength } && id[0] != '-' && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>An id to suggest for a certificate with these names: <c>wildcard-example-com</c> for <c>*.example.com</c>.</summary>
    public static string SuggestId(IEnumerable<string> names)
    {
        var name = names.FirstOrDefault() ?? string.Empty;
        var id = new string([.. name.Replace("*", "wildcard", StringComparison.Ordinal).ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        id = id.Length > MaxIdLength ? id[..MaxIdLength] : id;
        return id.Trim('-');
    }

    /// <summary>The name as it's compared and stored, or null when it isn't a DNS name a certificate can have.</summary>
    public static string? Normalize(string? name)
    {
        var text = GateSettings.NormalizeHostName(name ?? string.Empty);
        if (text.Any(c => !char.IsAscii(c)))
        {
            var wildcard = text.StartsWith("*.", StringComparison.Ordinal);
            try
            {
                text = (wildcard ? "*." : string.Empty) + new IdnMapping().GetAscii(wildcard ? text[2..] : text).ToLowerInvariant();
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        // An all-digit last label is an IP address (or part of one), never a DNS name.
        return GateSettings.IsValid(text) && !text.StartsWith('.') && !text[(text.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit) ? text : null;
    }

    /// <summary>
    /// The name a browser asked for, as HomePort's names and those in certificates are compared. .NET hands over an international
    /// name in its readable form, both from the TLS greeting and in <c>Request.Host</c>, whatever was sent.
    /// </summary>
    public static string Asked(string? name) => Normalize(name) ?? GateSettings.NormalizeHostName(name ?? string.Empty);

    /// <summary>The names typed for a signing request (spaces, commas or lines between them), or what's wrong with them.</summary>
    public static (List<string> Names, string? Problem) Parse(string? text)
    {
        var names = new List<string>();
        foreach (var raw in (text ?? string.Empty).Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Normalize(raw) is not { } name)
            {
                var shown = raw.Length > 80 ? raw[..80] + "…" : raw;
                return ([], $"\"{shown}\" isn't a name a certificate can have. Use names like homepage.example.com or *.example.com, without https:// or a port.");
            }

            if (!names.Contains(name))
            {
                names.Add(name);
            }

            if (names.Count > MaxRequested)
            {
                return ([], $"That's more than {MaxRequested} names. Split them over several certificates.");
            }
        }

        return names.Count == 0 ? ([], "Type at least one name, like homepage.example.com.") : (names, null);
    }

    /// <summary>Whether <paramref name="pattern"/> (from a certificate) covers <paramref name="host"/>: the same name, or a wildcard for its first label only.</summary>
    public static bool Covers(string pattern, string host) =>
        pattern == host ||
        (pattern.StartsWith("*.", StringComparison.Ordinal) && !host.StartsWith('*') && host.IndexOf('.') is > 0 and var dot && host.AsSpan(dot).SequenceEqual(pattern.AsSpan(1)));

    public static bool Covers(IEnumerable<string> patterns, string host) => patterns.Any(pattern => Covers(pattern, host));

    /// <summary>"example.com, *.example.com and 3 more".</summary>
    public static string Shorten(IReadOnlyCollection<string> names, int show = 3) =>
        names.Count <= show ? string.Join(", ", names)
        : string.Create(CultureInfo.InvariantCulture, $"{string.Join(", ", names.Take(show))} and {names.Count - show} more");
}
