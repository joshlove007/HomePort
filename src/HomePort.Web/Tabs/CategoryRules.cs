using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>Defaults and validation for tab categories (docs/spec/api/tabs.md). Category 0 is "Unsorted".</summary>
internal static class CategoryRules
{
    public const int NameLimit = 50;

    public const string UnsortedName = "Unsorted";

    /// <summary>
    /// A category with the next free key and last in order. Keys start at 1; 0 is kept for Unsorted. Keys tabs still
    /// point at count as used, so a new category never adopts the orphaned tabs of a deleted one.
    /// </summary>
    public static async Task<Category> NewAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var order = await db.Categories.MaxAsync(c => (int?)c.Order, cancellationToken) ?? 0;
        var categoryKey = await db.Categories.MaxAsync(c => (int?)c.CategoryId, cancellationToken) ?? 0;
        var tabKey = await db.Tabs.MaxAsync(t => (int?)t.CategoryId, cancellationToken) ?? 0;
        return new Category { Name = string.Empty, Order = order + 1, CategoryId = Math.Max(categoryKey, tabKey) + 1 };
    }

    public static async Task<AdminError?> CheckNameAsync(HomePortDb db, string? name, int categoryRowId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return AdminError.NotSupplied("Category name");
        }

        if (name.Length > NameLimit)
        {
            return AdminError.OverLimit(NameLimit);
        }

        return await db.Categories.AnyAsync(c => c.Name == name && c.Id != categoryRowId, cancellationToken)
            ? new AdminError(StatusCodes.Status409Conflict, $"Category name: {name} is already taken")
            : null;
    }

    public static AdminError? CheckImage(string? image) =>
        string.IsNullOrWhiteSpace(image) ? AdminError.NotSupplied("Category image") : null;

    public static async Task ClearOtherDefaultsAsync(HomePortDb db, Category category, CancellationToken cancellationToken)
    {
        if (category.IsDefault)
        {
            await db.Categories.Where(c => c.Id != category.Id && c.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsDefault, false), cancellationToken);
        }
    }

    /// <summary>Gives the categories (by row id) orders 1, 2, 3... in the sequence given.</summary>
    public static async Task ReorderAsync(HomePortDb db, IReadOnlyList<int> rowIds, CancellationToken cancellationToken)
    {
        var categories = await db.Categories.Where(c => rowIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
        for (var i = 0; i < rowIds.Count; i++)
        {
            if (categories.TryGetValue(rowIds[i], out var category))
            {
                category.Order = i + 1;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
