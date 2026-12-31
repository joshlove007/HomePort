using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HomePort.Data;

/// <summary>
/// Secrets (integration API keys, tokens) encrypted with ASP.NET Core Data Protection, whose keys live outside the
/// database in <c>&lt;data path&gt;/keys</c>. A copy of the database alone can't reveal them.
/// Values are never logged and never returned by any API; only the code that uses a secret reads it.
/// </summary>
public sealed partial class SecretStore(HomePortDb db, IDataProtectionProvider protection, TimeProvider time, SecretFileRule files, ILogger<SecretStore> logger)
{
    /// <summary>Prefix of a setting value that points at a file (for example a Docker secret) instead of a stored secret.</summary>
    public const string FileReferencePrefix = "file:";

    /// <summary>Which files such a value may name.</summary>
    public SecretFileRule Files { get; } = files;

    /// <summary>
    /// What the UI and API show instead of a stored secret. Sent back unchanged, it means "keep the stored value"
    /// (docs/spec/api/settings.md), so reading settings and saving them again never wipes a working credential.
    /// </summary>
    public const string Masked = "***Secure***";

    /// <summary>The Data Protection purpose of stored secrets (a restore re-protects them with it).</summary>
    public const string Purpose = "HomePort.Secrets";

    private readonly IDataProtector _protector = protection.CreateProtector(Purpose);

    public async Task SetAsync(string name, string plaintext, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(plaintext);

        var protectedValue = _protector.Protect(plaintext);
        var secret = await db.Secrets.FindAsync([name], cancellationToken);
        if (secret is null)
        {
            db.Secrets.Add(new Secret { Name = name, ProtectedValue = protectedValue, Updated = time.GetUtcNow().UtcDateTime });
        }
        else
        {
            secret.ProtectedValue = protectedValue;
            secret.Updated = time.GetUtcNow().UtcDateTime;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The plaintext, or null when there is no such secret or it can't be decrypted (the keys were lost or replaced).</summary>
    public async Task<string?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        var protectedValue = await db.Secrets.AsNoTracking()
            .Where(s => s.Name == name)
            .Select(s => s.ProtectedValue)
            .FirstOrDefaultAsync(cancellationToken);
        if (protectedValue is null)
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(protectedValue);
        }
        catch (CryptographicException)
        {
            LogUndecryptable(logger, name);
            return null;
        }
    }

    /// <summary>True when a secret with this name is stored, whether or not it can still be decrypted.</summary>
    public Task<bool> ExistsAsync(string name, CancellationToken cancellationToken = default) =>
        db.Secrets.AsNoTracking().AnyAsync(s => s.Name == name, cancellationToken);

    /// <summary>
    /// Says which save of this secret is stored now, without saying anything about its value: every save gives another one, also
    /// of the same value. Null when there's none.
    /// </summary>
    public async Task<string?> VersionAsync(string name, CancellationToken cancellationToken = default) =>
        await db.Secrets.AsNoTracking().Where(s => s.Name == name).Select(s => s.ProtectedValue).FirstOrDefaultAsync(cancellationToken) is { } value
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16]
            : null;

    public async Task RemoveAsync(string name, CancellationToken cancellationToken = default)
    {
        // Through the change tracker, so a later SetAsync in the same scope doesn't find a stale tracked row.
        var secret = await db.Secrets.FindAsync([name], cancellationToken);
        if (secret is not null)
        {
            db.Secrets.Remove(secret);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Whether a submitted value is <see cref="Masked"/>, whitespace around it ignored (a pasted or padded mask is still
    /// the mask). Every "keep the stored secret" decision uses this, so it always agrees with <see cref="ApplyAsync"/>.
    /// </summary>
    public static bool IsMasked(string? submitted) => submitted is not null && submitted.Trim() == Masked;

    /// <summary>Whether a submitted value leaves the stored secret as it is: null or <see cref="IsMasked"/>.</summary>
    public static bool KeepsStored([NotNullWhen(false)] string? submitted) => submitted is null || IsMasked(submitted);

    // Keys and tokens an app or provider made, by how their names end (docs/development.md "Secrets").
    private static readonly string[] MadeSecrets = ["apiKey", "ApiKey", "token", "Token", "clientSecret", "webhookSecret", ".secretKey", ".publicKey"];

    // Pi-hole 5 has a token here, Pi-hole 6 a password.
    private const string MayBePassword = "homepage.pihole.token";

    /// <summary>
    /// <paramref name="submitted"/> as it's stored under <paramref name="name"/>: without the spaces and line breaks that came along
    /// when a key or token was pasted. A password, and a secret HomePort doesn't know, stays as typed: a space can be part of it.
    /// </summary>
    [return: NotNullIfNotNull(nameof(submitted))]
    public static string? Cleaned(string name, string? submitted) =>
        name != MayBePassword && !name.StartsWith("unmapped.", StringComparison.Ordinal) &&
        Array.Exists(MadeSecrets, end => name.EndsWith(end, StringComparison.Ordinal)) ? submitted?.Trim() : submitted;

    /// <summary>
    /// Applies a value submitted from a form or the API: null or <see cref="Masked"/> (<see cref="IsMasked"/>) leaves the
    /// secret as it is, an empty string removes it, anything else replaces it, <see cref="Cleaned"/>.
    /// </summary>
    public async Task ApplyAsync(string name, string? submitted, CancellationToken cancellationToken = default)
    {
        if (KeepsStored(submitted))
        {
            return;
        }

        submitted = Cleaned(name, submitted);
        if (submitted.Length == 0)
        {
            await RemoveAsync(name, cancellationToken);
        }
        else
        {
            await SetAsync(name, submitted, cancellationToken);
        }
    }

    /// <summary>
    /// The value for a secret setting. If the setting holds a file reference such as <c>file:/run/secrets/plex_token</c>,
    /// the file is read (trailing whitespace trimmed) and nothing is stored; otherwise the stored secret <paramref name="name"/> is used. A file <see cref="SecretFileRule"/> refuses counts as missing.
    /// </summary>
    public async Task<string?> ResolveAsync(string name, string? settingValue, CancellationToken cancellationToken = default)
    {
        if (settingValue is null || !settingValue.StartsWith(FileReferencePrefix, StringComparison.Ordinal))
        {
            return await GetAsync(name, cancellationToken);
        }

        var (file, problem) = Files.Find(settingValue);
        if (problem is not null)
        {
            LogRefusedFile(logger, name, problem);
            return null;
        }

        var path = settingValue[FileReferencePrefix.Length..];
        if (file is null)
        {
            LogMissingFile(logger, name, path);
            return null;
        }

        try
        {
            if (await SecretFileRule.ReadAsync(file, cancellationToken) is { } text)
            {
                return text.TrimEnd();
            }

            LogUnusableFile(logger, name, path, SecretFileRule.MaxBytes / 1024);
            return null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // For example a Docker secret only root may read, or something that isn't a file and doesn't open. Treated like a missing file, so callers fail safe.
            LogUnreadableFile(logger, name, path, exception.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(EventId = 110, Level = LogLevel.Warning, Message = "Secret {Name} can't be decrypted. Were the Data Protection keys replaced? Enter it again.")]
    private static partial void LogUndecryptable(ILogger logger, string name);

    [LoggerMessage(EventId = 111, Level = LogLevel.Warning, Message = "Secret {Name} points at {Path}, where there's no file")]
    private static partial void LogMissingFile(ILogger logger, string name, string path);

    [LoggerMessage(EventId = 112, Level = LogLevel.Warning, Message = "Secret {Name} points at {Path}, which HomePort can't read ({Reason}). Check the file's owner and permissions.")]
    private static partial void LogUnreadableFile(ILogger logger, string name, string path, string reason);

    [LoggerMessage(EventId = 113, Level = LogLevel.Warning, Message = "Secret {Name} isn't read from the file its setting names. {Problem}")]
    private static partial void LogRefusedFile(ILogger logger, string name, string problem);

    [LoggerMessage(EventId = 114, Level = LogLevel.Warning, Message = "Secret {Name} points at {Path}, which is empty, not a regular file or larger than {Kilobytes} KB")]
    private static partial void LogUnusableFile(ILogger logger, string name, string path, int kilobytes);
}
