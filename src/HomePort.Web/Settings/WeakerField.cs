using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HomePort.Web.Settings;

/// <summary>
/// A field a token changed, as the audit log names it (<see cref="Auth.SignInChanges.ByTokenAction"/>), and whether it got
/// weaker. The security alerts compare that with what they alerted last (<see cref="SecurityAlerts.SecurityAlertThrottle"/>).
/// </summary>
/// <param name="Name">The area and the field: <c>sign-in maxLoginAttempts</c>.</param>
/// <param name="Weaker">It protects less than before the change, or may: nobody can say so of other group mappings or another secret.</param>
/// <param name="Level">For a number, stricter ones too: how weak it is now, higher is weaker. Below zero for one where less is weaker.</param>
/// <param name="Now">For anything else, and for what decides who signs in also when it isn't weaker: a mark for what it is now, never the value.</param>
/// <param name="Was">The same for what it was.</param>
internal sealed partial record WeakerField(string Name, bool Weaker = false, long? Level = null, string? Now = null, string? Was = null)
{
    private const string Same = " (same effect)";

    /// <summary>It's stored another way and does the same, such as group mappings in another order: nothing to alert about.</summary>
    public bool SameEffect { get; init; }

    // Made anew at every start, so a mark says nothing about the value. The alerts only remember theirs until then too.
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    /// <summary>The field for people: how far a number went, and only that it may be weaker for anything else.</summary>
    public string Words => SameEffect ? Name + Same : Level is { } level ? $"{Name} ({(Weaker ? "weaker" : "stricter")}: {LevelWords(level, Weaker)})" : Weaker ? $"{Name}{MayBe}" : Name;

    private const string MayBe = " (may be weaker)";

    /// <summary>As it's saved in the audit log; <see cref="Read"/> reads it back.</summary>
    public string Saved => Now is null ? Words : $"{Name} ({(Weaker ? "weaker " : string.Empty)}#{Now} was #{Was})";

    public static string LevelWords(long level, bool weaker = true) => $"{(level < 0 == weaker ? "down" : "up")} to {Math.Abs(level).ToString(CultureInfo.InvariantCulture)}";

    public static string Mark(string value) => Convert.ToHexStringLower(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes(value)))[..12];

    /// <summary>
    /// A secret with another value, or removed. Whether that's weaker can't be told, so it may be, and every one is another: the marks are made
    /// up each time and say nothing about the secret, not even whether it's one from before.
    /// </summary>
    public static WeakerField Replaced(string name) => new(name, true, Now: RandomNumberGenerator.GetHexString(12, lowercase: true), Was: RandomNumberGenerator.GetHexString(12, lowercase: true));

    public static WeakerField Read(string saved)
    {
        if (saved.EndsWith(Same, StringComparison.Ordinal))
        {
            return new(saved[..^Same.Length]) { SameEffect = true };
        }

        if (Marked().Match(saved) is { Success: true } marked)
        {
            return new(marked.Groups[1].Value, marked.Groups[2].Success, Now: marked.Groups[3].Value, Was: marked.Groups[4].Value);
        }

        return Numbered().Match(saved) is { Success: true } numbered && long.TryParse(numbered.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            (numbered.Groups[2].Value == "weaker") is var weaker
            ? new(numbered.Groups[1].Value, weaker, numbered.Groups[3].Value == "down" == weaker ? -number : number)
            : new(saved);
    }

    /// <summary>At the end of the entry: which of <see cref="TokenFields.Parts"/> sign-in uses after the change.</summary>
    public static string SavedInUse(IEnumerable<string> parts) => $" (in use:{string.Concat(parts.Select(part => " " + part))})";

    /// <summary>Takes <see cref="SavedInUse"/> off <paramref name="fields"/>. All of them when it isn't there: an entry that was cut off says nothing.</summary>
    public static IReadOnlyList<string> TakeInUse(ref string fields)
    {
        if (InUse().Match(fields) is not { Success: true } found)
        {
            return TokenFields.Parts;
        }

        fields = fields[..found.Index];
        return found.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>An audit entry's text without the marks and <see cref="SavedInUse"/>, which are only for the alerts.</summary>
    public static string WithoutMarks(string detail) => InUse().Replace(Marks().Replace(detail, match => match.Groups[1].Success ? MayBe : string.Empty), string.Empty);

    [GeneratedRegex("^(.+) \\((weaker )?#([0-9a-f]{12}) was #([0-9a-f]{12})\\)$")]
    private static partial Regex Marked();

    [GeneratedRegex("^(.+) \\((weaker|stricter): (up|down) to ([0-9]{1,18})\\)$")]
    private static partial Regex Numbered();

    [GeneratedRegex(" \\((weaker )?#[0-9a-f]{12} was #[0-9a-f]{12}\\)")]
    private static partial Regex Marks();

    [GeneratedRegex(" \\(in use:((?: directory| single-sign-on)*)\\)$")]
    private static partial Regex InUse();
}
