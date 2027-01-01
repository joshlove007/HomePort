using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Tabs;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Compat;

/// <summary>Organizr-compatible category routes, docs/spec/api/tabs.md. All need level 1. <c>{id}</c> is the row id.</summary>
internal static class CategoriesCompatEndpoints
{
    public static RouteGroupBuilder MapCategoriesCompat(this RouteGroupBuilder api)
    {
        api.MapGet("/categories", TabsCompatEndpoints.ListAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapPost("/categories", CreateAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        api.MapPut("/categories", ReorderAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapPut("/categories/{id:int}", UpdateAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        api.MapDelete("/categories/{id:int}", DeleteAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        return api;
    }

    private static async Task<IResult> CreateAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var category = await CategoryRules.NewAsync(db, cancellationToken);
            var invalid = Apply(body, category, out _)
                ?? await CategoryRules.CheckNameAsync(db, category.Name, category.Id, cancellationToken)
                ?? CategoryRules.CheckImage(category.Image);
            if (invalid is not null)
            {
                return invalid;
            }

            await CategoryRules.ClearOtherDefaultsAsync(db, category, cancellationToken);
            db.Categories.Add(category);
            await db.SaveChangesAsync(cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "category.create", AdminAudit.Describe("Category", category.Id, category.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Category added");
    }

    private static async Task<IResult> UpdateAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        if (!await db.Categories.AnyAsync(c => c.Id == id, cancellationToken))
        {
            return OrganizrResponse.Error("No category info found", StatusCodes.Status404NotFound);
        }

        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var category = await db.Categories.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
            if (category is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "No category info found");
            }

            var invalid = Apply(body, category, out var changed)
                ?? (body.Has("category") ? await CategoryRules.CheckNameAsync(db, category.Name, category.Id, cancellationToken) : null)
                ?? (body.Has("image") ? CategoryRules.CheckImage(category.Image) : null);
            if (invalid is not null)
            {
                return invalid;
            }

            await CategoryRules.ClearOtherDefaultsAsync(db, category, cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "category.update", AdminAudit.Describe("Category", category.Id, category.Name, changed));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Category info updated");
    }

    private static async Task<IResult> ReorderAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var list = (await CompatBody.ReadAsync(http.Request)).ReadOrderList();
        if (list is not { } order)
        {
            return OrganizrResponse.Error("data is empty or not in array", StatusCodes.Status422UnprocessableEntity);
        }

        // The valid elements before a malformed one still apply (the spec), together with their audit entry.
        if (await ApplyOrderAsync(db, order.Items, CompatCaller.From(http), time, cancellationToken) is { } error)
        {
            return error.ToCompatResult();
        }

        return order.Malformed
            ? OrganizrResponse.Error("data is malformed", StatusCodes.Status422UnprocessableEntity)
            : OrganizrResponse.Success(message: "Category Order updated");
    }

    /// <summary>Sets the orders and records the change in one transaction: all of it is saved, or none.</summary>
    internal static Task<AdminError?> ApplyOrderAsync(HomePortDb db, IReadOnlyList<(int Id, int Order)> items, CurrentUser caller, TimeProvider time, CancellationToken cancellationToken) =>
        AdminWrite.RunAsync(db, async () =>
        {
            foreach (var (id, position) in items)
            {
                await db.Categories.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Order, position), cancellationToken);
            }

            AdminAudit.Add(db, caller, time, "category.reorder", $"{items.Count} category(ies)");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>Tabs in the deleted category are left alone; the portal shows them as Unsorted.</summary>
    private static async Task<IResult> DeleteAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            if (await db.Categories.FirstOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } category)
            {
                return new AdminError(StatusCodes.Status404NotFound, "id not found");
            }

            db.Categories.Remove(category);
            AdminAudit.Add(db, CompatCaller.From(http), time, "category.delete", AdminAudit.Describe("Category", category.Id, category.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Category deleted", statusCode: StatusCodes.Status204NoContent);
    }

    /// <summary>
    /// Name, image, default and order. <c>category_id</c> is assigned on create and never changed here, because tabs
    /// point at it.
    /// </summary>
    private static AdminError? Apply(CompatBody body, Category category, out List<string> changed)
    {
        changed = [];
        body.ReadText("category", changed, value => category.Name = value ?? string.Empty);
        body.ReadText("image", changed, value => category.Image = value);
        body.ReadFlag("default", changed, value => category.IsDefault = value);
        return body.ReadInt("order", changed, value => category.Order = value);
    }
}
