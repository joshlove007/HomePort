namespace HomePort.Import;

/// <summary>
/// The parsed <c>config.php</c>. Keeps track of which keys the importer has used, so everything else can be kept in
/// the "unmapped" bag. Only keys present in the file are here; missing keys take Organizr's defaults (settings.md).
/// </summary>
internal sealed class OrganizrConfig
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
    /// "password" is encrypted (<see cref="IsEncrypted"/>); tokens, API keys, client secrets, webhooks and cookies are
    /// stored in clear. Errs on the side of treating a key as secret.
    /// </summary>
    public static bool IsSecret(string key)
    {
        if (IsEncrypted(key) || ClearSecrets.Contains(key))
        {
            return true;
        }

        var lower = key.ToLowerInvariant();
        return lower.Contains("token", StringComparison.Ordinal) ||
               lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("apikey", StringComparison.Ordinal) ||
               lower.Contains("api-key", StringComparison.Ordinal) ||
               lower.Contains("webhook", StringComparison.Ordinal) ||
               lower.EndsWith("cookie", StringComparison.Ordinal) ||
               key.EndsWith("API", StringComparison.Ordinal);
    }

    /// <summary>Organizr encrypts keys whose name contains "password" (data-model.md §3).</summary>
    public static bool IsEncrypted(string key) => key.Contains("password", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> ClearSecrets = new(StringComparer.Ordinal)
    {
        "organizrHash",
        "organizrAPI",
        "plexID",
    };
}
