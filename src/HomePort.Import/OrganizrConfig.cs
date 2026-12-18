using System.Text.RegularExpressions;

namespace HomePort.Import;

/// <summary>
/// The parsed <c>config.php</c>. Keeps track of which keys the importer has used, so everything else can be kept in
/// the "unmapped" bag. Only keys present in the file are here; missing keys take Organizr's defaults (settings.md).
/// </summary>
internal sealed partial class OrganizrConfig
{
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    private OrganizrConfig(OrderedDictionary<string, object?> values) => Values = values;

    public OrderedDictionary<string, object?> Values { get; }

    public static OrganizrConfig Load(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new ImportException("The config.php file doesn't exist.");
        }

        if (info.Length > MaxFileBytes)
        {
            throw new ImportException("config.php is larger than 1 MB, which no Organizr config is. Is it the right file?");
        }

        return new OrganizrConfig(PhpConfigParser.Parse(File.ReadAllText(path)));
    }

    public static OrganizrConfig Parse(string text) => new(PhpConfigParser.Parse(text));

    public const int MaxFileBytes = 1024 * 1024;

    public bool Has(string key) => Values.ContainsKey(key);

    /// <summary>The raw value, marking the key as used.</summary>
    public object? Take(string key)
    {
        _used.Add(key);
        return Values.GetValueOrDefault(key);
    }

    public string? Text(string key) => Loose.Text(Take(key));

    public bool IsUsed(string key) => _used.Contains(key);

    /// <summary>
    /// Whether a key holds a secret (data-model.md §3, settings.md "Secret" column): every key whose name contains
    /// "password" is encrypted (<see cref="IsEncrypted"/>); tokens, API keys, client secrets, hashes, webhooks and cookies
    /// are stored in clear. Errs on the side of treating a key as secret. Also used for keys nested inside arrays.
    /// </summary>
    public static bool IsSecret(string key)
    {
        if (IsEncrypted(key) || ClearSecrets.Contains(key))
        {
            return true;
        }

        var lower = key.ToLowerInvariant();
        if (SecretFragments.Any(fragment => lower.Contains(fragment, StringComparison.Ordinal)) || key.EndsWith("API", StringComparison.Ordinal))
        {
            return true;
        }

        // Whole words only, so "authKey" or "api_key" count but "Keycloak" doesn't.
        return Words().Matches(key).Any(word => SecretWords.Contains(word.Value));
    }

    /// <summary>Whether a nested array holds a secret-looking key at any depth.</summary>
    public static bool ContainsSecret(OrderedDictionary<string, object?> values) =>
        values.Any(entry => IsSecret(entry.Key) || (entry.Value is OrderedDictionary<string, object?> nested && ContainsSecret(nested)));

    /// <summary>Organizr encrypts keys whose name contains "password" (data-model.md §3).</summary>
    public static bool IsEncrypted(string key) => key.Contains("password", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] SecretFragments = ["password", "token", "secret", "apikey", "api-key", "api_key", "webhook", "cookie"];

    private static readonly HashSet<string> SecretWords = new(StringComparer.OrdinalIgnoreCase) { "key", "keys", "hash", "passwd", "pwd" };

    [GeneratedRegex("[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+")]
    private static partial Regex Words();

    private static readonly HashSet<string> ClearSecrets = new(StringComparer.Ordinal)
    {
        "organizrHash",
        "organizrAPI",
        "plexID",
    };
}
