using System.ComponentModel.DataAnnotations;

namespace HomePort.Data;

/// <summary>A menu group of tabs.</summary>
public sealed class Category
{
    /// <summary>Row id, used by the category routes.</summary>
    [Key]
    public int Id { get; set; }

    /// <summary>
    /// The key tabs point at (<see cref="Tab.CategoryId"/>), separate from <see cref="Id"/> as in Organizr.
    /// 0 is the built-in "Unsorted" category.
    /// </summary>
    public int CategoryId { get; set; }

    [MaxLength(50)]
    public required string Name { get; set; }

    public int Order { get; set; }

    [MaxLength(1000)]
    public string? Image { get; set; }

    /// <summary>The category new tabs get when none is given. Only one category has it.</summary>
    public bool IsDefault { get; set; }

    /// <summary>Who manages the category: people in HomePort, or a service integration such as Rigging (as <see cref="Tab.Owner"/>).</summary>
    public ItemOwner Owner { get; set; }

    /// <summary>The owner's own name for it, for example a Rigging group id. Null for HomePort's own categories.</summary>
    [MaxLength(100)]
    public string? OwnerRef { get; set; }
}
