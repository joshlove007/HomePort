using System.Globalization;
using System.Text;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Auth;

namespace HomePort.Web.Users.Identity;

/// <summary>One scalar attribute as a source read it. <see cref="Value"/> null means the source has none (which clears it).</summary>
internal sealed record IdentityValue(string? Value);

/// <summary>
/// What one source (the directory or a single sign-on provider) says about a person, cleaned up: control characters
/// removed, lengths capped, addresses checked and lower-cased. A null property means the field wasn't read (not mapped,
/// unreadable, or a provider that doesn't vouch for it) and must not be changed; an <see cref="IdentityValue"/> with a
/// null value or an empty list means the source has nothing for it.
/// </summary>
internal sealed record IdentityValues
{
    public const int DisplayNameLimit = 200;
    public const int PrincipalNameLimit = 254;
    public const int EmailLimit = 254;
    public const int UsernameLimit = 100;
    public const int MaxOtherEmails = 20;

    public IdentityValue? DisplayName { get; init; }

    public IdentityValue? Username { get; init; }

    public IdentityValue? PrincipalName { get; init; }

    public IdentityValue? Email { get; init; }

    public IReadOnlyList<string>? OtherEmails { get; init; }

    /// <summary>
    /// The values of a directory entry, or null when the entry wasn't read (no lookup, or it failed): then nothing may
    /// change, because missing attributes would otherwise clear what HomePort has.
    /// </summary>
    public static IdentityValues? FromDirectory(LdapPerson person, IdentityMapping mapping, IdentityDefaults defaults)
    {
        if (person.Values is not { } values)
        {
            return null;
        }

        IEnumerable<string> Read(string name) => values.TryGetValue(name, out var found) ? found : [];
        return Build(mapping, defaults, Read, identifiersVouched: true, email: null);
    }

    /// <summary>
    /// The values in a sign-in's claims. <paramref name="identifiersVouched"/>: the provider vouches for its names (Entra
    /// members of the configured tenant, presets with a login claim, generic providers an admin trusts); otherwise only the
    /// display name is read. <paramref name="trustedEmail"/> is the address the provider vouches for: the standard
    /// <c>email</c> claim is only used when it's that one. <paramref name="graphOtherMails"/>: Entra's <c>otherMails</c>
    /// from Graph, null when not read.
    /// </summary>
    public static IdentityValues FromClaims(
        JsonElement claims, IdentityMapping mapping, IdentityDefaults defaults, bool identifiersVouched, string? trustedEmail, IReadOnlyList<string>? graphOtherMails = null)
    {
        IEnumerable<string> Read(string name) => ClaimStrings(claims, name);
        var values = Build(mapping, defaults, Read, identifiersVouched, trustedEmail);
        if (values.OtherEmails is { } others && mapping.GraphOtherMails && defaults.CanUseGraph)
        {
            // Without Graph's answer the list is incomplete, so it isn't changed at all.
            values = values with { OtherEmails = graphOtherMails is null ? null : CleanEmails(others.Concat(graphOtherMails)) };
        }

        return values;
    }

    private static IdentityValues Build(IdentityMapping mapping, IdentityDefaults defaults, Func<string, IEnumerable<string>> read, bool identifiersVouched, string? email)
    {
        // The first value, and the attribute or claim that supplied it.
        (string Name, string Value)? FirstFrom(IReadOnlyList<string> names, Func<string, IEnumerable<string>> reader) =>
            names.Select(name => reader(name).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) is { } value ? (name, value) : ((string, string)?)null)
                .FirstOrDefault(found => found is not null);

        string? First(IReadOnlyList<string> names) => FirstFrom(names, read)?.Value;

        // A provider's standard email claim only counts when the provider vouches for that very address.
        IEnumerable<string> Addresses(string name) =>
            defaults.IsDirectory || name != StandardEmailClaim ? read(name) : read(name).Where(value => Vouched(value, email));

        var displayNames = mapping.Names(IdentityField.DisplayName, defaults);
        var usernames = mapping.Names(IdentityField.Username, defaults);
        var principals = identifiersVouched ? mapping.Names(IdentityField.PrincipalName, defaults) : null;
        var emails = identifiersVouched ? mapping.Names(IdentityField.Email, defaults) : null;
        var others = identifiersVouched ? mapping.Names(IdentityField.OtherEmails, defaults) : null;

        return new IdentityValues
        {
            DisplayName = displayNames is null ? null : new(CleanDisplayName(First(displayNames))),
            Username = usernames is null ? null : new(CleanName(First(usernames), UsernameLimit)),
            PrincipalName = principals is null ? null : CleanPrincipal(First(principals)),
            Email = emails is null ? null : PrimaryEmail(emails, FirstFrom(emails, Addresses), read, email, defaults.IsDirectory),
            OtherEmails = others is null ? null : CleanEmails(others.SelectMany(Addresses)),
        };
    }

    private const string StandardEmailClaim = "email";

    // The provider's standard email claim only counts when the provider vouches for that very address (verified, or the
    // tenant's own), whichever position it has in the mapping; other claims an admin picked count whenever the provider
    // vouches for its names. The claim that supplied the value decides, so a fallback list can't sneak an unverified one in.
    private static IdentityValue? PrimaryEmail(
        IReadOnlyList<string> names, (string Name, string Value)? found, Func<string, IEnumerable<string>> read, string? trustedEmail, bool directory)
    {
        if (found is not { } pair)
        {
            // An unverified standard claim was passed over: the address stays as it is rather than being cleared.
            var skipped = !directory && names.Contains(StandardEmailClaim) && read(StandardEmailClaim).Any(v => !string.IsNullOrWhiteSpace(v));
            return skipped ? null : new IdentityValue(null);
        }

        var (name, raw) = pair;

        if (!directory && name == StandardEmailClaim && !Vouched(raw, trustedEmail))
        {
            return null;
        }

        // A value that isn't an address (or is the reserved guest one) is left alone rather than clearing a good one.
        return CleanEmail(raw) is { } address ? new IdentityValue(address) : null;
    }

    private static bool Vouched(string value, string? trustedEmail) =>
        trustedEmail is not null && string.Equals(value.Trim(), trustedEmail.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Control characters dropped, runs of white space made one space, at most <see cref="DisplayNameLimit"/> characters.</summary>
    public static string? CleanDisplayName(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var text = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                if (text.Length > 0 && text[^1] != ' ')
                {
                    text.Append(' ');
                }
            }
            else if (!char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
            {
                text.Append(c);
            }
        }

        var clean = Cut(text.ToString().Trim(), DisplayNameLimit);
        return clean.Length == 0 ? null : clean;
    }

    /// <summary>A principal name: no white space or control characters, at most 254 characters; otherwise not read at all.</summary>
    private static IdentityValue? CleanPrincipal(string? value)
    {
        if (value is null)
        {
            return new IdentityValue(null);
        }

        var trimmed = value.Trim();
        return trimmed.Length is > 0 and <= PrincipalNameLimit && !trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) && !User.IsReservedEmail(trimmed)
            ? new IdentityValue(trimmed)
            : null;
    }

    private static string? CleanName(string? value, int limit)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > limit || trimmed.Any(char.IsControl) ? null : trimmed;
    }

    /// <summary>
    /// An address as HomePort stores it: <c>smtp:</c> (Exchange's <c>proxyAddresses</c>) dropped, valid, at most 254
    /// characters and not the reserved guest address. Other prefixed values (<c>x500:</c>, <c>sip:</c>) aren't addresses.
    /// </summary>
    public static string? CleanEmail(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        var at = text.IndexOf('@', StringComparison.Ordinal);
        if (colon >= 0 && (at < 0 || colon < at))
        {
            if (!text.StartsWith("smtp:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            text = text[5..].Trim();
        }

        return text.Length is > 0 and <= EmailLimit && UserRules.IsValidEmail(text) && !User.IsReservedEmail(text) ? text : null;
    }

    /// <summary>Valid addresses, lower case, without duplicates, at most <see cref="MaxOtherEmails"/>.</summary>
    public static IReadOnlyList<string> CleanEmails(IEnumerable<string> values) =>
        [.. values.Select(CleanEmail).OfType<string>().Select(e => e.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Take(MaxOtherEmails)];

    /// <summary>The strings in a claim: a string is one, an array its string items.</summary>
    public static IEnumerable<string> ClaimStrings(JsonElement claims, string name)
    {
        if (claims.ValueKind != JsonValueKind.Object || !claims.TryGetProperty(name, out var value))
        {
            return [];
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)],
            _ => [],
        };
    }

    // Never split a surrogate pair.
    private static string Cut(string text, int limit) =>
        text.Length <= limit ? text : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
}
