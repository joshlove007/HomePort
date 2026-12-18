using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>A group of bookmarks on the Bookmarks page.</summary>
public sealed class BookmarkCategory
{
    [Key]
    public int Id { get; set; }

    /// <summary>The key bookmarks point at (<see cref="Bookmark.CategoryId"/>), separate from <see cref="Id"/> as in Organizr.</summary>
    public int CategoryId { get; set; }

    [MaxLength(50)]
    public required string Name { get; set; }

    public int Order { get; set; }

    public bool IsDefault { get; set; }
}
