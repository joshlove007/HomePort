using System.Globalization;

namespace HomePort.Web.Hosting;

/// <summary>How old a public suffix list is, see <see cref="PublicSuffixList.AgeOf"/>.</summary>
internal enum PublicSuffixListAge
{
    Current,

    /// <summary>From 180 days: an Admin should hear about it.</summary>
    Old,

    /// <summary>After more than 365 days, or nobody knows.</summary>
    Outdated,
}

/// <summary>
/// Which names strangers share (<c>com</c>, <c>co.uk</c>, <c>duckdns.org</c>), and so which hosts belong to one site, by
/// the same list and rules browsers use (https://publicsuffix.org/list/), its private section included. The list is a file
/// in this repository, never downloaded at run time: PublicSuffixes/README.md says where it's from and how to update it.
/// </summary>
internal sealed class PublicSuffixList
{
    internal const string ResourceName = "PublicSuffixList.dat";

    private static readonly Lazy<PublicSuffixList> Bundled = new(() =>
    {
        using var reader = new StreamReader(typeof(PublicSuffixList).Assembly.GetManifestResourceStream(ResourceName)!);
        return Parse(reader);
    });

    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    // "*.ck" as "ck", and "!www.ck" as "www.ck".
    private readonly HashSet<string> _wildcards = new(StringComparer.Ordinal);
    private readonly HashSet<string> _exceptions = new(StringComparer.Ordinal);

    private PublicSuffixList()
    {
    }

    /// <summary>The day of the list that comes with HomePort: its commit's, since this copy of the file doesn't say. Changes with the file.</summary>
    public static DateOnly? Date { get; } = new(2026, 12, 23);

    /// <summary>What a list from <paramref name="date"/> is worth on <paramref name="today"/>; without a date it's outdated.</summary>
    public static PublicSuffixListAge AgeOf(DateOnly? date, DateOnly today) => date is not { } day ? PublicSuffixListAge.Outdated
        : (today.DayNumber - day.DayNumber) switch
        {
            > 365 => PublicSuffixListAge.Outdated,
            >= 180 => PublicSuffixListAge.Old,
            _ => PublicSuffixListAge.Current,
        };

    /// <summary>The list that comes with HomePort.</summary>
    public static PublicSuffixList Default => Bundled.Value;

    /// <summary>Reads the list's own file format. A rule it doesn't know is an error: a list with holes calls a shared name yours.</summary>
    public static PublicSuffixList Parse(TextReader reader)
    {
        var list = new PublicSuffixList();
        var idn = new IdnMapping();
        while (reader.ReadLine() is { } line)
        {
            // A rule is what comes before the first white space.
            var end = line.AsSpan().IndexOfAny(' ', '\t');
            var rule = end < 0 ? line : line[..end];
            if (rule.Length == 0 || rule.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var (rules, name) = rule[0] == '!' ? (list._exceptions, rule[1..])
                : rule.StartsWith("*.", StringComparison.Ordinal) ? (list._wildcards, rule[2..])
                : (list._names, rule);
            if (name.AsSpan().IndexOfAny('*', '!', '/') >= 0 || name.Split('.').Any(label => label.Length == 0))
            {
                throw new FormatException($"The public suffix list has a rule HomePort doesn't know: {rule}");
            }

            rules.Add(idn.GetAscii(name).ToLowerInvariant());
        }

        return list;
    }

    /// <summary>
    /// The domain somebody registered that <paramref name="host"/> is in (<c>ship.example.co.uk</c>: <c>example.co.uk</c>).
    /// Null for an IP address, for a public suffix itself, and for something that isn't a name. An ending the list doesn't
    /// have (<c>.lan</c>) counts as a suffix. A trailing dot stays: to browsers that's another name.
    /// </summary>
    public string? RegistrableDomain(string host)
    {
        var name = Plain(host);
        var dot = name.EndsWith('.') ? "." : string.Empty;
        var labels = Labels(name[..^dot.Length]);
        return labels is null || SuffixLength(labels) is var suffix && suffix >= labels.Length ? null : string.Join('.', labels[^(suffix + 1)..]) + dot;
    }

    /// <summary>Whether <paramref name="domain"/> is a public suffix: a name under which strangers have names of their own.</summary>
    public bool IsSuffix(string domain) => Labels(Plain(domain).TrimEnd('.')) is { } labels && SuffixLength(labels) >= labels.Length;

    /// <summary>Whether browsers take the two for one site, apart from the scheme: the same registrable domain, or the same host where there's none.</summary>
    public bool SameSite(string a, string b) => (RegistrableDomain(a) ?? Plain(a)) == (RegistrableDomain(b) ?? Plain(b));

    /// <summary>The name both hosts sit right under when many people share it (<c>duckdns.org</c>), so they're two sites; otherwise null.</summary>
    public string? SharedParent(string a, string b)
    {
        var (one, other) = (Plain(a), Plain(b));
        var parent = one[(one.IndexOf('.', StringComparison.Ordinal) + 1)..];
        return one != other && parent.Contains('.', StringComparison.Ordinal) && other[(other.IndexOf('.', StringComparison.Ordinal) + 1)..] == parent && IsSuffix(parent)
            ? parent : null;
    }

    private static string Plain(string host) => HostNames.Ascii(host.Trim().Trim('[', ']')).ToLowerInvariant();

    private static string[]? Labels(string name) =>
        Uri.CheckHostName(name) == UriHostNameType.Dns && name.Split('.') is var labels && labels.All(label => label.Length > 0) ? labels : null;

    // How many labels the public suffix has: an exception wins, then the longest rule, then the last label.
    private int SuffixLength(string[] labels)
    {
        for (var at = 0; at < labels.Length; at++)
        {
            if (_exceptions.Contains(From(at)))
            {
                return labels.Length - at - 1;
            }
        }

        for (var at = 0; at < labels.Length; at++)
        {
            if (_names.Contains(From(at)) || (at + 1 < labels.Length && _wildcards.Contains(From(at + 1))))
            {
                return labels.Length - at;
            }
        }

        return 1;

        string From(int at) => string.Join('.', labels[at..]);
    }
}
