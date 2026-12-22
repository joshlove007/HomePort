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

    /// <summary>
    /// A safety copy taken before a restore whose database swap hasn't happened (yet, or ever, when it wasn't applied): an
    /// ordinary backup of the database as it was. It becomes <see cref="BeforeRestore"/> once the swap is done.
    /// </summary>
    public const string BeforeFailedRestore = "before-failed-restore";

    /// <summary>What a backup without a note is: the copy taken before migrations.</summary>
    public const string Automatic = "automatic";

    /// <summary>A backup whose note is there but can't be read: it could be a safety copy, so the retention leaves it.</summary>
    public const string Unreadable = "unreadable";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string PathFor(string backupPath) => backupPath + ".json";

    /// <summary>Best effort: a backup without a note is still a backup.</summary>
    public void Write(string backupPath)
    {
        try
        {
            Save(backupPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Writes the note or throws: the safety copy before a restore needs it, since it's what keeps the copy out of the retention.</summary>
    public void Save(string backupPath) => File.WriteAllBytes(PathFor(backupPath), JsonSerializer.SerializeToUtf8Bytes(this, Json));

    /// <summary>
    /// The backup's note, an <see cref="Automatic"/> one when it has none, or an <see cref="Unreadable"/> one when it has
    /// one that can't be read.
    /// </summary>
    public static BackupNote Read(string backupPath)
    {
        var path = PathFor(backupPath);
        if (!File.Exists(path))
        {
            return new BackupNote(Automatic, null, null);
        }

        try
        {
            if (new FileInfo(path).Length < 4096 && JsonSerializer.Deserialize<BackupNote>(File.ReadAllBytes(path), Json) is { Kind: not null } note)
            {
                return note;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return new BackupNote(Unreadable, null, null);
    }
}
