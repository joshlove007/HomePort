using System.Text.Json;

namespace HomePort.Web.Backups;

/// <summary>
/// The note beside a backup (<c>homeport-…db.json</c>): why it was made, the HomePort version that made it and the
/// newest migration in it. Holds no data from the database.
/// </summary>
internal sealed record BackupNote(string Kind, string? Version, string? Migration)
{
    public const string Manual = "manual";
    public const string Scheduled = "scheduled";
    public const string BeforeRestore = "before-restore";

    /// <summary>What a backup without a note is: the copy taken before migrations.</summary>
    public const string Automatic = "automatic";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string PathFor(string backupPath) => backupPath + ".json";

    /// <summary>Best effort: a backup without a note is still a backup.</summary>
    public void Write(string backupPath)
    {
        try
        {
            File.WriteAllBytes(PathFor(backupPath), JsonSerializer.SerializeToUtf8Bytes(this, Json));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The backup's note, or an <see cref="Automatic"/> one when it has none (or it can't be read).</summary>
    public static BackupNote Read(string backupPath)
    {
        try
        {
            var path = PathFor(backupPath);
            if (File.Exists(path) && new FileInfo(path).Length < 4096 &&
                JsonSerializer.Deserialize<BackupNote>(File.ReadAllBytes(path), Json) is { Kind: not null } note)
            {
                return note;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return new BackupNote(Automatic, null, null);
    }
}
