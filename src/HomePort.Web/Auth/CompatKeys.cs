using System.Security.Cryptography;
using HomePort.Data;

namespace HomePort.Web.Auth;

/// <summary>Settings section <c>compat</c>: values Organizr-compatible clients depend on (names as docs/import.md uses).</summary>
internal sealed class CompatSettings
{
    public const string Section = "compat";

    /// <summary>Organizr's install <c>uuid</c>: the session cookie is <c>organizr_token_&lt;uuid&gt;</c>. Generated when missing; the importer keeps the old one.</summary>
    public string? Uuid { get; set; }

    /// <summary>Other properties of the section (the forward-auth settings), kept when the uuid is saved.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? Other { get; set; }
}

/// <summary>
/// The install-wide compat values: the cookie name, the token signing key (<c>compat.organizrHash</c>) and the API key
/// (<c>compat.apiKey</c>). The signing key is generated the first time it's needed; the API key only on request.
/// </summary>
internal sealed class CompatKeys(SettingsStore settings, SecretStore secrets)
{
    public const string CookiePrefix = "organizr_token_";
    public const string HashSecret = "compat.organizrHash";
    public const string ApiKeySecret = "compat.apiKey";
    public const int ApiKeyLength = 20;

    private const string Alphanumerics = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    // Two first requests at once must not each generate (and store) a different value.
    private static readonly SemaphoreSlim CreateLock = new(1, 1);

    public async Task<string> GetCookieNameAsync(CancellationToken cancellationToken)
    {
        var compat = await settings.GetAsync<CompatSettings>(CompatSettings.Section, cancellationToken);
        if (!string.IsNullOrWhiteSpace(compat.Uuid))
        {
            return CookiePrefix + compat.Uuid;
        }

        await CreateLock.WaitAsync(cancellationToken);
        try
        {
            compat = await settings.GetAsync<CompatSettings>(CompatSettings.Section, cancellationToken);
            if (string.IsNullOrWhiteSpace(compat.Uuid))
            {
                compat.Uuid = Guid.NewGuid().ToString();
                await settings.SaveAsync(CompatSettings.Section, compat, cancellationToken);
            }

            return CookiePrefix + compat.Uuid;
        }
        finally
        {
            CreateLock.Release();
        }
    }

    /// <summary>The HMAC key for compat tokens, created (30 random characters) if there is none yet.</summary>
    public async Task<string> GetSigningKeyAsync(CancellationToken cancellationToken)
    {
        if (await secrets.GetAsync(HashSecret, cancellationToken) is { Length: > 0 } existing)
        {
            return existing;
        }

        await CreateLock.WaitAsync(cancellationToken);
        try
        {
            if (await secrets.GetAsync(HashSecret, cancellationToken) is { Length: > 0 } raced)
            {
                return raced;
            }

            var created = RandomString(30);
            await secrets.SetAsync(HashSecret, created, cancellationToken);
            return created;
        }
        finally
        {
            CreateLock.Release();
        }
    }

    /// <summary>The API key, or null when none was set or generated.</summary>
    public async Task<string?> GetApiKeyAsync(CancellationToken cancellationToken) =>
        await secrets.GetAsync(ApiKeySecret, cancellationToken) is { Length: ApiKeyLength } key ? key : null;

    /// <summary>Replaces the API key with a new random one and returns it (shown to the admin once).</summary>
    public async Task<string> GenerateApiKeyAsync(CancellationToken cancellationToken)
    {
        var key = RandomString(ApiKeyLength);
        await secrets.SetAsync(ApiKeySecret, key, cancellationToken);
        return key;
    }

    internal static string RandomString(int length) => RandomNumberGenerator.GetString(Alphanumerics, length);
}
