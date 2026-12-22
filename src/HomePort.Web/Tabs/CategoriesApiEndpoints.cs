using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Tabs;

/// <summary>
/// <c>/api/admin/v1/categories</c> (docs/admin-api.md "Tabs, categories and groups"): read with <c>read</c>, change with
/// <c>config:apply</c>, through <see cref="CategoryRules"/> as the categories section and the Organizr-compatible routes
/// do. Categories have no owner of their own yet, so they're HomePort's: a token limited to one owner's items reads them
/// but changes none. <c>{id}</c> is the row id; tabs point at <c>categoryId</c>.
/// </summary>
internal static class CategoriesApiEndpoints
{
    /// <summary>A category; <see cref="CategoryId"/> is what tabs point at. The ETag leaves out <see cref="Order"/>, as a tab's does.</summary>
    internal sealed record CategoryView(int Id, int CategoryId, string Name, string? Image, bool Default, int Order, string Owner, string? OwnerRef)
    {
        [JsonIgnore]
        public string ETag => ETags.For(this with { Order = 0 });

        public static CategoryView From(Category category) => new(
            category.Id, category.CategoryId, category.Name, category.Image, category.IsDefault, category.Order, ItemOwners.Name(ItemOwner.HomePort), null);
    }

    internal sealed record CategoryList(IReadOnlyList<CategoryView> Items);

    internal sealed record CategoryOrder(IReadOnlyList<int> Ids);

    /// <summary>The body of <c>POST /categories</c> and <c>PATCH /categories/{id}</c>; a field left out stays as it is.</summary>
    internal sealed class CategoryBody
    {
        public string? Name { get; set; }
        public string? Image { get; set; }
        public bool? Default { get; set; }
    }

    public static void MapCategoriesAdminApi(this RouteGroupBuilder api)
    {
        var categories = api.MapGroup("/categories").WithTags("Categories");

        categories.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("categories.list")
            .WithSummary("Every category in menu order")
            .Produces<CategoryList>();

        categories.MapGet("/{id:int}", GetAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("categories.get")
            .WithSummary("One category, with its ETag")
            .Produces<CategoryView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        categories.MapPost("/", CreateAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithIdempotency()
            .WithName("categories.create")
            .WithSummary("Add a category")
            .Accepts<CategoryBody>("application/json")
            .Produces<CategoryView>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        categories.MapPatch("/{id:int}", PatchAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("categories.update")
            .WithSummary("Change the fields the body gives")
            .Accepts<CategoryBody>("application/json")
            .Produces<CategoryView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        categories.MapDelete("/{id:int}", DeleteAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("categories.delete")
            .WithSummary("Delete a category; its tabs stay and show as Unsorted")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);

        categories.MapGet("/order", GetOrderAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("categories.order.get")
            .WithSummary("Every category's id in menu order, with its ETag")
            .Produces<CategoryOrder>();

        categories.MapPut("/order", PutOrderAsync)
            .RequireAdminApi(AgentScopes.ConfigApply)
            .WithName("categories.order.update")
            .WithSummary("Put the categories in a new order: every category's id once")
            .Accepts<TabsApiEndpoints.OrderBody>("application/json")
            .Produces<CategoryOrder>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> ListAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var categories = await call.Db.Categories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        return TypedResults.Ok(new CategoryList([.. categories.Select(CategoryView.From)]));
    }

    private static async Task<IResult> GetAsync(AdminCall call, int id, CancellationToken cancellationToken)
    {
        if (await call.Db.Categories.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } category)
        {
            return NotFound.ToProblem();
        }

        var view = CategoryView.From(category);
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> CreateAsync(AdminCall call, HttpRequest request, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<CategoryBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        var db = call.Db;
        Category? category = null;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            if (call.MayChange(ItemOwner.HomePort) is { } notYours)
            {
                return notYours;
            }

            category = await CategoryRules.NewAsync(db, cancellationToken);
            var refused = Apply(body, sent, category)
                ?? await CategoryRules.CheckNameAsync(db, category.Name, category.Id, cancellationToken)
                ?? CategoryRules.CheckImage(category.Image);
            if (refused is not null)
            {
                return refused;
            }

            await CategoryRules.ClearOtherDefaultsAsync(db, category, cancellationToken);
            db.Categories.Add(category);
            await db.SaveChangesAsync(cancellationToken);
            AdminAudit.Add(call, "category.create", AdminAudit.Describe("Category", category.Id, category.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = CategoryView.From(category!);
        return ETags.With(TypedResults.Created($"{AdminApiEndpoints.BasePath}/categories/{view.Id}", view), view.ETag);
    }

    private static async Task<IResult> PatchAsync(
        AdminCall call, int id, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, sent, problem) = await ApiBody.ReadAsync<CategoryBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        var db = call.Db;
        Category? category = null;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            category = await db.Categories.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
            if (category is null)
            {
                return NotFound;
            }

            if (ETags.Mismatch(CategoryView.From(category).ETag, ifMatch) is { } changedSince)
            {
                return changedSince;
            }

            var refused = call.MayChange(ItemOwner.HomePort)
                ?? Apply(body, sent, category)
                ?? (sent.Contains("name") ? await CategoryRules.CheckNameAsync(db, category.Name, category.Id, cancellationToken) : null)
                ?? (sent.Contains("image") ? CategoryRules.CheckImage(category.Image) : null);
            if (refused is not null)
            {
                return refused;
            }

            var changed = db.Entry(category).Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToList();
            if (changed.Count == 0)
            {
                return null;
            }

            await CategoryRules.ClearOtherDefaultsAsync(db, category, cancellationToken);
            AdminAudit.Add(call, "category.update", AdminAudit.Describe("Category", category.Id, category.Name, changed));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var view = CategoryView.From(category!);
        return ETags.With(TypedResults.Ok(view), view.ETag);
    }

    private static async Task<IResult> DeleteAsync(AdminCall call, int id, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var db = call.Db;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            if (await db.Categories.FirstOrDefaultAsync(c => c.Id == id, cancellationToken) is not { } category)
            {
                return NotFound;
            }

            if ((ETags.Mismatch(CategoryView.From(category).ETag, ifMatch) ?? call.MayChange(ItemOwner.HomePort)) is { } refused)
            {
                return refused;
            }

            // Its tabs stay and show as Unsorted, as on the categories page.
            db.Categories.Remove(category);
            AdminAudit.Add(call, "category.delete", AdminAudit.Describe("Category", category.Id, category.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToProblem() ?? TypedResults.NoContent();
    }

    private static async Task<IResult> GetOrderAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var order = await OrderAsync(call.Db, cancellationToken);
        return ETags.With(TypedResults.Ok(order), ETags.For(order));
    }

    private static async Task<IResult> PutOrderAsync(
        AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, _, problem) = await ApiBody.ReadAsync<TabsApiEndpoints.OrderBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        if (body.Ids is not { } ids)
        {
            return ApiBody.Invalid("Send { \"ids\": [...] }: every category's id once, in the new order.");
        }

        var db = call.Db;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var current = await OrderAsync(db, cancellationToken);
            if ((ETags.Mismatch(ETags.For(current), ifMatch) ?? call.MayChange(ItemOwner.HomePort)) is { } refused)
            {
                return refused;
            }

            if (ids.Count != current.Ids.Count || ids.Distinct().Count() != ids.Count || ids.Except(current.Ids).Any())
            {
                return new AdminError(StatusCodes.Status422UnprocessableEntity, "Send every category's id once, in the new order.", Code: "validation");
            }

            await CategoryRules.ReorderAsync(db, ids, cancellationToken);
            AdminAudit.Add(call, "category.reorder", $"{ids.Count} category(ies)");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        var order = await OrderAsync(db, cancellationToken);
        return ETags.With(TypedResults.Ok(order), ETags.For(order));
    }

    private static async Task<CategoryOrder> OrderAsync(HomePortDb db, CancellationToken cancellationToken) =>
        new(await db.Categories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).Select(c => c.Id).ToListAsync(cancellationToken));

    /// <summary>Copies the fields that were sent. <c>categoryId</c> is given on create and never changes: tabs point at it.</summary>
    private static AdminError? Apply(CategoryBody body, HashSet<string> sent, Category category)
    {
        if (sent.Contains("default") && body.Default is null)
        {
            return new AdminError(StatusCodes.Status422UnprocessableEntity, "default is true or false.", Code: "validation");
        }

        if (sent.Contains("name"))
        {
            category.Name = body.Name?.Trim() ?? string.Empty;
        }

        if (sent.Contains("image"))
        {
            category.Image = string.IsNullOrWhiteSpace(body.Image) ? null : body.Image.Trim();
        }

        if (body.Default is { } isDefault)
        {
            category.IsDefault = isDefault;
        }

        return category.Image?.Length > 1000
            ? new AdminError(StatusCodes.Status422UnprocessableEntity, "image is at most 1000 characters.", Code: "validation")
            : null;
    }

    private static readonly AdminError NotFound = new(StatusCodes.Status404NotFound, "There's no category with that id.", Code: "category.not-found");
}
