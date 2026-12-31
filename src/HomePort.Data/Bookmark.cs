using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

public sealed class Bookmark
{
    public int Id { get; set; }

    [MaxLength(50)]
    public required string Name { get; set; }

    [MaxLength(2000)]
    public required string Url { get; set; }

    /// <summary>Refers to <see cref="BookmarkCategory.CategoryId"/>.</summary>
    public int CategoryId { get; set; }

    public int Order { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Callers with group id &lt;= this see the bookmark.</summary>
    public int GroupId { get; set; } = GroupLevels.User;

    [MaxLength(1000)]
    public string? Image { get; set; }

    [MaxLength(50)]
    public string? BackgroundColor { get; set; }

    [MaxLength(50)]
    public string? TextColor { get; set; }

    /// <summary>The same values in a row of its own, for a page that changes what it shows before it's saved.</summary>
    public Bookmark Copy() => (Bookmark)MemberwiseClone();
}
