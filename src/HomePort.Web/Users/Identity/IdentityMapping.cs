using System.Text.RegularExpressions;

namespace HomePort.Web.Users.Identity;

/// <summary>The identity attributes a directory or single sign-on provider can supply for an account.</summary>
internal enum IdentityField
{
    DisplayName,
    Username,
    PrincipalName,
    Email,
    OtherEmails,
}

/// <summary>
/// Which directory attributes (LDAP) or claims (OIDC) fill an account's identity attributes, stored as the
/// <c>attributes</c> property of the <c>ldap</c> section and of each <c>oidc.&lt;provider&gt;</c> section (HomePort's
/// own keys; Organizr has none). An empty value uses the source's default (<see cref="IdentityDefaults"/>); a scalar
/// field may list several names separated by commas, and the first one with a value wins. A field in
/// <see cref="NotSynced"/> isn't read at all, so it stays editable in HomePort.
/// </summary>
internal sealed partial class IdentityMapping
{
    public string DisplayName { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string PrincipalName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    /// <summary>Multi-valued attributes or claims, all of whose values count (for example <c>otherMailbox</c>, <c>proxyAddresses</c>).</summary>
    public List<string> OtherEmails { get; set; } = [];

    /// <summary>Fields not read from this source (<see cref="IdentityField"/> names).</summary>
    public List<string> NotSynced { get; set; } = [];

    /// <summary>
    /// Microsoft Entra only: also read <c>otherMails</c> from Microsoft Graph at sign-in, with the access token the sign-in
    /// already has (Graph's <c>/me</c> needs only <c>User.Read</c>, which Entra's default scopes include).
    /// </summary>
    public bool GraphOtherMails { get; set; }

    /// <summary>The names to read for <paramref name="field"/>, in order, or null when the field isn't read from this source.</summary>
    public IReadOnlyList<string>? Names(IdentityField field, IdentityDefaults defaults)
    {
        if (!Syncs(field))
        {
            return null;
        }

        var configured = field == IdentityField.OtherEmails ? OtherEmails.SelectMany(Split).ToList() : Split(Configured(field));
        var names = (configured.Count > 0 ? configured : defaults.For(field))
            .Where(name => IsAllowedName(name, defaults.IsDirectory))
            .Distinct(NameComparer(defaults.IsDirectory))
            .ToList();
        var graph = field == IdentityField.OtherEmails && ReadsGraphOtherMails(defaults);
        return names.Count > 0 || graph ? names : null;
    }

    /// <summary>LDAP attribute names ignore case; claim names don't (<c>name</c> and <c>Name</c> are two claims).</summary>
    public static StringComparer NameComparer(bool directory) => directory ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Whether a sign-in asks Graph for <c>otherMails</c>: switched on, for a provider that can (Entra), and only while
    /// other addresses are read from it at all.
    /// </summary>
    public bool ReadsGraphOtherMails(IdentityDefaults defaults) => GraphOtherMails && defaults.CanUseGraph && Syncs(IdentityField.OtherEmails);

    /// <summary>Whether <paramref name="field"/> is read from this source at all.</summary>
    public bool Maps(IdentityField field, IdentityDefaults defaults) => Names(field, defaults) is not null;

    /// <summary>False when an admin switched <paramref name="field"/> off for this source.</summary>
    public bool Syncs(IdentityField field) =>
        !NotSynced.Any(name => string.Equals(name, field.ToString(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The configured text of a field (several names comma separated).</summary>
    public string Configured(IdentityField field) => field switch
    {
        IdentityField.DisplayName => DisplayName,
        IdentityField.Username => Username,
        IdentityField.PrincipalName => PrincipalName,
        IdentityField.Email => Email,
        _ => string.Join(", ", OtherEmails),
    };

    /// <summary>Sets the configured text of a field.</summary>
    public void Configure(IdentityField field, string? text)
    {
        var value = Clean(text);
        switch (field)
        {
            case IdentityField.DisplayName:
                DisplayName = value;
                break;
            case IdentityField.Username:
                Username = value;
                break;
            case IdentityField.PrincipalName:
                PrincipalName = value;
                break;
            case IdentityField.Email:
                Email = value;
                break;
            default:
                OtherEmails = Split(text);
                break;
        }
    }

    /// <summary>Turns reading <paramref name="field"/> from this source on or off.</summary>
    public void SetSyncs(IdentityField field, bool syncs)
    {
        NotSynced.RemoveAll(name => string.Equals(name, field.ToString(), StringComparison.OrdinalIgnoreCase));
        if (!syncs)
        {
            NotSynced.Add(field.ToString());
        }
    }

    /// <summary>
    /// Trims and checks every name: each must be an attribute (LDAP) or claim (OIDC) name, and none may be one that holds
    /// a password, key or token. Returns the problem, or null.
    /// </summary>
    public string? Normalize(bool directory)
    {
        DisplayName = Clean(DisplayName);
        Username = Clean(Username);
        PrincipalName = Clean(PrincipalName);
        Email = Clean(Email);
        OtherEmails = [.. OtherEmails.SelectMany(Split).Distinct(NameComparer(directory))];
        NotSynced = [.. Enum.GetValues<IdentityField>().Where(field => !Syncs(field)).Select(field => field.ToString())];
        GraphOtherMails &= !directory;
        var all = new[] { DisplayName, Username, PrincipalName, Email }.SelectMany(Split).Concat(OtherEmails);
        return all.FirstOrDefault(name => !IsAllowedName(name, directory)) is { } bad
            ? $"'{Shorten(bad)}' can't be used: use {(directory ? "an LDAP attribute name (letters, digits and -)" : "a claim name")} that doesn't hold a password, key or token."
            : null;
    }

    /// <summary>
    /// A name that may be read: LDAP attribute names are letters, digits and <c>-</c>; claim names may also have
    /// <c>_ . : /</c>. Names that usually hold secrets (passwords, LAPS, keys, tokens, hashes) are never read.
    /// </summary>
    public static bool IsAllowedName(string name, bool directory)
    {
        if (!(directory ? LdapName() : ClaimName()).IsMatch(name))
        {
            return false;
        }

        var lower = name.ToLowerInvariant();
        return !Denied.Any(lower.Contains);
    }

    private static readonly string[] Denied =
    [
        "password", "pwd", "secret", "token", "credential", "hash", "laps", "nonce", "privatekey", "principalkey", "supplemental",
        "keyversion", "keycredential",
    ];

    private static string Shorten(string text) => text.Length > 64 ? text[..64] + "…" : text;

    private static string Clean(string? value) => string.Join(", ", Split(value));

    private static List<string> Split(string? value) =>
        [.. (value ?? string.Empty).Split([',', ' ', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9-]{0,62}$")]
    private static partial Regex LdapName();

    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9_.:/-]{0,99}$")]
    private static partial Regex ClaimName();
}

/// <summary>What a source reads when its mapping leaves a field empty.</summary>
internal sealed record IdentityDefaults(
    bool IsDirectory, string[] DisplayName, string[] Username, string[] PrincipalName, string[] Email, string[] OtherEmails, bool CanUseGraph = false)
{
    public IReadOnlyList<string> For(IdentityField field) => field switch
    {
        IdentityField.DisplayName => DisplayName,
        IdentityField.Username => Username,
        IdentityField.PrincipalName => PrincipalName,
        IdentityField.Email => Email,
        _ => OtherEmails,
    };

    /// <summary>The defaults as the admin page shows them (a placeholder).</summary>
    public string Describe(IdentityField field) => For(field) is { Count: > 0 } names ? string.Join(", ", names) : "(none)";

    /// <summary>The directory's defaults by its type (<c>LdapSettings.DirectoryType</c>).</summary>
    public static IdentityDefaults ForDirectory(string? directoryType) => directoryType switch
    {
        "openLdap" => new(true, ["displayName", "cn"], ["uid"], [], ["mail"], []),
        "freeIpa" => new(true, ["displayName", "cn"], ["uid"], ["krbPrincipalName"], ["mail"], []),
        _ => new(true, ["displayName"], ["sAMAccountName"], ["userPrincipalName"], ["mail"], ["otherMailbox"]),
    };

    /// <summary>
    /// A single sign-on provider's defaults; <paramref name="loginClaim"/> is the preset's own login name claim, if any.
    /// Only Entra can read Graph.
    /// </summary>
    public static IdentityDefaults ForProvider(string? loginClaim, bool entra) =>
        new(false, ["name"], [loginClaim ?? "preferred_username"], ["upn", "preferred_username"], ["email"], [], entra);
}
