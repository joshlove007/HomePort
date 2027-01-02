using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using HomePort.Web.Users.Avatars;

namespace HomePort.Web.Auth;

/// <summary>The sign-in page's background photo (settings section <c>signin.background</c>).</summary>
internal sealed class SigninBackgroundSettings : ReadableWhenDamaged
{
    public const string Section = "signin.background";

    public const int MinDim = 20;
    public const int MaxDim = 80;
    public const int DefaultDim = 45;

    /// <summary>The photo's file name in <c>&lt;DataPath&gt;/images/signin</c> (its content hash and extension), or null for the default background.</summary>
    public string? File { get; set; }

    /// <summary>How much the dark overlay over the photo dims it, in percent.</summary>
    public int Dim { get; set; } = DefaultDim;

    public int EffectiveDim => Math.Clamp(Dim, MinDim, MaxDim);
}

/// <summary>
/// Stores the sign-in background an admin uploads (JPEG, PNG or WebP, at most <see cref="MaxBytes"/>, checked from the
/// bytes) under a name made of its content hash, so its URL changes whenever the photo does and the file can be cached
/// for good. Served to everyone by <see cref="SigninBackgroundEndpoints"/>, since the sign-in page shows it.
/// </summary>
internal sealed class SigninBackground(HomePortOptions options, SettingsStore settings)
{
    public const int MaxBytes = 8 * 1024 * 1024;

    // Every change to the photo, its settings and its files, one at a time across the process: each reads the stored
    // settings and writes them back, so two at once could point the settings at a file the other just deleted.
    private static readonly SemaphoreSlim Mutations = new(1, 1);

    public const string UrlPrefix = "/signin/background/";

    public string Folder => Path.Combine(options.ResolvedDataPath, "images", "signin");

    /// <summary>Why <paramref name="bytes"/> can't be a sign-in background, or null when it can; with its extension.</summary>
    public static (string? Extension, string? Error) Check(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
        {
            return (null, "That file is empty.");
        }

        if (bytes.Length > MaxBytes)
        {
            return (null, TooBig);
        }

        var extension = IconFiles.Sniff(bytes);
        if (extension is not (".jpg" or ".png" or ".webp"))
        {
            return (null, WrongType);
        }

        return ImageCheck.IsWellFormed(bytes, extension) ? (extension, null) : (null, NotAnImage);
    }

    public const string NotAnImage = "That file isn't a complete JPEG, PNG or WebP image.";

    public const string TooBig = "Choose an image of at most 8 MB.";

    public const string WrongType = "Choose a JPEG, PNG or WebP image.";

    public Task<SigninBackgroundSettings> GetSettingsAsync(CancellationToken cancellationToken) =>
        settings.GetAsync<SigninBackgroundSettings>(SigninBackgroundSettings.Section, cancellationToken);

    /// <summary>For the page that repairs them (<see cref="SettingsStore.GetToRepairAsync{T}"/>).</summary>
    public Task<SigninBackgroundSettings> GetToRepairAsync(CancellationToken cancellationToken) =>
        settings.GetToRepairAsync<SigninBackgroundSettings>(SigninBackgroundSettings.Section, cancellationToken);

    /// <summary>Where the current photo is served, or null when there is none (or its file has gone).</summary>
    public string? UrlFor(SigninBackgroundSettings current) =>
        current.File is { } file && IsFileName(file) && System.IO.File.Exists(Path.Combine(Folder, file)) ? UrlPrefix + file : null;

    /// <summary>Stores <paramref name="bytes"/> as the background and removes the previous photo. Returns an error message, or null when saved.</summary>
    public async Task<string?> SaveAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        var (extension, error) = Check(bytes);
        if (error is not null)
        {
            return error;
        }

        var name = Convert.ToHexStringLower(SHA256.HashData(bytes))[..20] + extension;
        await Mutations.WaitAsync(cancellationToken);
        try
        {
            await PublishAsync(name, bytes, cancellationToken);
            var current = await settings.GetToRepairAsync<SigninBackgroundSettings>(SigninBackgroundSettings.Section, cancellationToken);
            var previous = current.File;
            current.File = name;
            await settings.SaveWholeAsync(SigninBackgroundSettings.Section, current, cancellationToken);
            if (previous != name)
            {
                Delete(previous);
            }
        }
        finally
        {
            Mutations.Release();
        }

        return null;
    }

    /// <summary>Goes back to the default background.</summary>
    public async Task RemoveAsync(CancellationToken cancellationToken)
    {
        await Mutations.WaitAsync(cancellationToken);
        try
        {
            var current = await settings.GetToRepairAsync<SigninBackgroundSettings>(SigninBackgroundSettings.Section, cancellationToken);
            var previous = current.File;
            current.File = null;
            await settings.SaveWholeAsync(SigninBackgroundSettings.Section, current, cancellationToken);
            Delete(previous);
        }
        finally
        {
            Mutations.Release();
        }
    }

    /// <summary>
    /// Changes only the dim strength, on the settings as they're stored now (a photo another admin just uploaded stays).
    /// Returns the previous and new value, or null when nothing changed.
    /// </summary>
    public async Task<(int From, int To)?> SaveDimAsync(int dim, CancellationToken cancellationToken)
    {
        dim = Math.Clamp(dim, SigninBackgroundSettings.MinDim, SigninBackgroundSettings.MaxDim);
        await Mutations.WaitAsync(cancellationToken);
        try
        {
            var current = await settings.GetToRepairAsync<SigninBackgroundSettings>(SigninBackgroundSettings.Section, cancellationToken);
            var previous = current.EffectiveDim;
            if (!current.Damaged && current.Dim == dim)
            {
                return null;
            }

            current.Dim = dim;
            await settings.SaveWholeAsync(SigninBackgroundSettings.Section, current, cancellationToken);
            return (previous, dim);
        }
        finally
        {
            Mutations.Release();
        }
    }
    /// <summary>
    /// Puts the photo in place under <paramref name="name"/> without ever exposing a partial file: the name is served to
    /// everyone and cached for a year. A complete copy (same hash, same length) is left alone; otherwise the bytes go to a
    /// temporary file first and are moved into place in one step.
    /// </summary>
    private async Task PublishAsync(string name, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, name);
        var existing = new FileInfo(path);
        if (existing.Exists && existing.Length == bytes.Length)
        {
            return;
        }

        // Not a name IsFileName accepts, so it's never served.
        var temporary = Path.Combine(Folder, $".upload-{Guid.NewGuid():N}.tmp");
        try
        {
            await System.IO.File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            System.IO.File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                System.IO.File.Delete(temporary);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Harmless: never served, and the next upload doesn't need it.
            }
        }
    }

    /// <summary>Only names this class writes: hex, then one of the allowed extensions. Nothing else in the data folder is reachable.</summary>
    public static bool IsFileName(string file) =>
        Path.GetExtension(file) is ".jpg" or ".png" or ".webp" &&
        Path.GetFileNameWithoutExtension(file) is { Length: 20 } stem && stem.All(char.IsAsciiHexDigitLower);

    private void Delete(string? file)
    {
        if (file is null || !IsFileName(file))
        {
            return;
        }

        try
        {
            System.IO.File.Delete(Path.Combine(Folder, file));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file being served right now (Windows) stays behind; nothing refers to it any more.
        }
    }
}
