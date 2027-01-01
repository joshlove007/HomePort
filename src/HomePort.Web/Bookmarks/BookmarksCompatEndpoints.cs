using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Compat;
using HomePort.Web.Homepage;
using HomePort.Web.Homepage.Widgets.Bookmarks;
using HomePort.Web.Tabs;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Bookmarks;

/// <summary>
/// Organizr's Bookmarks plugin routes under <c>/api/v2/plugins/bookmark</c> (docs/spec/api/plugins.md). While the
/// plugin is off every route answers the default envelope (200, data null), whoever asks. <c>tabs</c> are bookmarks
/// here, as in Organizr. Mapped by the Bookmarks homepage widget, which owns the Organizr routes of this feature.
/// </summary>
internal static class BookmarksCompatEndpoints
{
    /// <summary>Gated content: a browser must ask again rather than reuse what another caller may have seen.</summary>
    private const string PrivateNoCache = "private, no-cache";

    public static void MapBookmarksCompat(this RouteGroupBuilder api)
    {
        // A group filter runs before the endpoints' own filters, so "plugin off" wins over the level check.
        var plugin = api.MapGroup("/plugins/bookmark").AddEndpointFilter(RequirePluginAsync);

        plugin.MapGet("/page", PageAsync).WithWidgetErrors(BookmarksWidget.WidgetType);
        plugin.MapGet("/setup/tab", SetupTabAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
        plugin.MapGet("/setup/category", SetupCategoryAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();

        plugin.MapGet("/tabs", ListAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        plugin.MapGet("/categories", ListAsync).RequireCompatGroup(GroupLevels.CoAdmin);
        plugin.MapGet("/tabs/{id:int}", GetAsync);

        plugin.MapPost("/tabs", CreateAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        plugin.MapPut("/tabs", ReorderAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
        plugin.MapPut("/tabs/{id:int}", UpdateAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
        plugin.MapDelete("/tabs/{id:int}", DeleteAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();

        plugin.MapPost("/categories", CreateCategoryAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireCompatFormKey();
        plugin.MapPut("/categories", ReorderCategoriesAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
        plugin.MapPut("/categories/{id:int}", UpdateCategoryAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
        plugin.MapDelete("/categories/{id:int}", DeleteCategoryAsync).RequireCompatGroup(GroupLevels.CoAdmin).RequireSameOrigin();
    }

    private static async ValueTask<object?> RequirePluginAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var settings = await BookmarksSettings.ReadAsync(http.RequestServices.GetRequiredService<SettingsStore>(), http.RequestAborted);
        return settings.PluginEnabled ? await next(context) : OrganizrResponse.Success();
    }

    /// <summary>
    /// <see cref="CompatFormKey"/> only covers POST. PUT, DELETE and the state-changing setup GETs must come from
    /// HomePort's own pages too (or a script without browser origin headers, such as one using the API key): the compat
    /// cookie is SameSite=None, so another site could send it.
    /// </summary>
    private static TBuilder RequireSameOrigin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter((context, next) =>
            CompatFormKey.IsSameOrigin(context.HttpContext.Request)
                ? next(context)
                : ValueTask.FromResult<object?>(OrganizrResponse.Error(
                    $"Not authorized for current Route: {context.HttpContext.Request.PathBase}{context.HttpContext.Request.Path}",
                    StatusCodes.Status401Unauthorized)));

    // ---- The page ----------------------------------------------------------------------------------------------

    /// <summary>
    /// The bookmarks the caller may see, as an HTML fragment. Unlike Organizr (anyone, once a Bookmarks tab exists),
    /// HomePort only answers callers who can see a Bookmarks tab or the Bookmarks homepage widget, and admins.
    /// </summary>
    private static async Task<IResult> PageAsync(HttpContext http, HomePortDb db)
    {
        http.Response.Headers.CacheControl = PrivateNoCache;
        var caller = CompatCaller.From(http);
        if (!await MaySeePageAsync(http, db, caller))
        {
            return OrganizrResponse.NotAuthorized();
        }

        var sections = await BookmarkPage.LoadAsync(db, caller.GroupId, http.RequestAborted);
        return OrganizrResponse.Success(await RenderAsync(http.RequestServices, sections));
    }

    internal static async Task<bool> MaySeePageAsync(HttpContext http, HomePortDb db, CurrentUser caller)
    {
        if (caller.Meets(GroupLevels.Admin) ||
            (await BookmarkRules.FindTabsAsync(db, http.RequestAborted)).Any(tab => TabVisibility.IsVisible(tab, caller.GroupId)))
        {
            return true;
        }

        var (context, _) = await HomepageGate.CheckCompatAsync(http, BookmarksWidget.WidgetType);
        return context is not null;
    }

    /// <summary>Renders <see cref="BookmarkList"/> to a string, so the fragment is encoded exactly like the Bookmarks tab.</summary>
    internal static async Task<string> RenderAsync(IServiceProvider services, IReadOnlyList<BookmarkSection> sections)
    {
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(BookmarkList.Sections)] = sections });
            return (await renderer.RenderComponentAsync<BookmarkList>(parameters)).ToHtmlString();
        });
    }

    // ---- Setup -------------------------------------------------------------------------------------------------

    private static async Task<IResult> SetupTabAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        (List<Tab> Tabs, bool Created) result = ([], false);
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var (tabs, created, failure) = await BookmarkRules.EnsureTabAsync(db, cancellationToken);
            if (failure is not null)
            {
                return failure;
            }

            if (created)
            {
                AdminAudit.Add(db, CompatCaller.From(http), time, "tab.create", AdminAudit.Describe("Tab", tabs[0].Id, tabs[0].Name));
                await db.SaveChangesAsync(cancellationToken);
            }

            result = (tabs, created);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult()
            ?? OrganizrResponse.Success(result.Tabs.Select(tab => CompatRows.Tab(tab)), result.Created ? "Tab created" : "Tab already exists");
    }

    private static async Task<IResult> SetupCategoryAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var created = false;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            created = await BookmarkRules.EnsureCategoryAsync(db, cancellationToken);
            if (created)
            {
                AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark-category.create", $"Bookmark category '{BookmarkRules.UnsortedName}'");
                await db.SaveChangesAsync(cancellationToken);
            }

            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        var categories = await db.BookmarkCategories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        return OrganizrResponse.Success(categories.Select(CategoryRow), created ? "Category created" : "Categories already exists");
    }

    // ---- Bookmarks ---------------------------------------------------------------------------------------------

    /// <summary>All bookmarks, bookmark categories and groups: the payload of GET tabs and GET categories.</summary>
    private static async Task<IResult> ListAsync(HttpContext http, HomePortDb db)
    {
        http.Response.Headers.CacheControl = PrivateNoCache;
        var cancellationToken = http.RequestAborted;
        var bookmarks = await db.Bookmarks.AsNoTracking().OrderBy(b => b.Order).ThenBy(b => b.Id).ToListAsync(cancellationToken);
        var categories = await db.BookmarkCategories.AsNoTracking().OrderBy(c => c.Order).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var groups = await db.Groups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(cancellationToken);
        return OrganizrResponse.Success(new
        {
            tabs = bookmarks.Select(Row),
            categories = categories.Select(CategoryRow),
            groups = groups.Select(CompatRows.Group),
        });
    }

    private static async Task<IResult> GetAsync(int id, HttpContext http, HomePortDb db)
    {
        http.Response.Headers.CacheControl = PrivateNoCache;
        var bookmark = await db.Bookmarks.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, http.RequestAborted);
        if (bookmark is null)
        {
            return OrganizrResponse.Error("id not found", StatusCodes.Status404NotFound);
        }

        return CompatCaller.From(http).Meets(bookmark.GroupId) ? OrganizrResponse.Success(Row(bookmark)) : OrganizrResponse.NotAuthorized();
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
            var bookmark = await BookmarkRules.NewAsync(db, cancellationToken);
            if ((Apply(body, bookmark, out _) ?? await BookmarkRules.ValidateAsync(db, bookmark, BookmarkRules.Words.Organizr, cancellationToken)) is { } invalid)
            {
                return invalid;
            }

            db.Bookmarks.Add(bookmark);
            await db.SaveChangesAsync(cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark.create", AdminAudit.Describe("Bookmark", bookmark.Id, bookmark.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Tab added");
    }

    private static async Task<IResult> UpdateAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        if (!await db.Bookmarks.AnyAsync(b => b.Id == id, cancellationToken))
        {
            return OrganizrResponse.Error("No tab info found", StatusCodes.Status404NotFound);
        }

        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            // Read again inside the transaction: the bookmark may have gone meanwhile.
            var bookmark = await db.Bookmarks.FirstOrDefaultAsync(b => b.Id == id, cancellationToken);
            if (bookmark is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "No tab info found");
            }

            var invalid = Apply(body, bookmark, out var changed)
                ?? (body.Has("name") ? await BookmarkRules.CheckNameAsync(db, bookmark.Name, bookmark.Id, BookmarkRules.Words.Organizr, cancellationToken) : null)
                ?? (body.Has("url") ? BookmarkRules.CheckUrl(bookmark.Url, BookmarkRules.Words.Organizr) : null)
                ?? (body.Has("image") ? BookmarkRules.CheckImage(bookmark.Image, BookmarkRules.Words.Organizr) : null)
                ?? (body.Has("background_color") ? BookmarkRules.CheckColor(bookmark.BackgroundColor, BookmarkRules.Words.Organizr.BackgroundColor) : null)
                ?? (body.Has("text_color") ? BookmarkRules.CheckColor(bookmark.TextColor, BookmarkRules.Words.Organizr.TextColor) : null);
            if (invalid is not null)
            {
                return invalid;
            }

            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark.update", AdminAudit.Describe("Bookmark", bookmark.Id, bookmark.Name, changed));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Tab info updated");
    }

    private static async Task<IResult> ReorderAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        if ((await CompatBody.ReadAsync(http.Request)).ReadOrderList() is not { } order)
        {
            return OrganizrResponse.Error("data is empty or not in array", StatusCodes.Status422UnprocessableEntity);
        }

        // The valid elements before a malformed one still apply, as for tabs.
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            await BookmarkRules.SetBookmarkOrdersAsync(db, order.Items, cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark.reorder", $"{order.Items.Count} bookmark(s)");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        return order.Malformed
            ? OrganizrResponse.Error("data is malformed", StatusCodes.Status422UnprocessableEntity)
            : OrganizrResponse.Success(message: "Tab Order updated");
    }

    private static async Task<IResult> DeleteAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            if (await db.Bookmarks.FirstOrDefaultAsync(b => b.Id == id, cancellationToken) is not { } bookmark)
            {
                return new AdminError(StatusCodes.Status404NotFound, "id not found");
            }

            db.Bookmarks.Remove(bookmark);
            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark.delete", AdminAudit.Describe("Bookmark", bookmark.Id, bookmark.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Tab deleted", statusCode: StatusCodes.Status204NoContent);
    }

    /// <summary>Copies the bookmark fields that were sent; unknown keys are ignored. Fails only on a bad number.</summary>
    private static AdminError? Apply(CompatBody body, Bookmark bookmark, out List<string> changed)
    {
        changed = [];
        body.ReadText("name", changed, value => bookmark.Name = value ?? string.Empty);
        body.ReadText("url", changed, value => bookmark.Url = value ?? string.Empty);
        body.ReadText("image", changed, value => bookmark.Image = value);
        body.ReadText("background_color", changed, value => bookmark.BackgroundColor = value);
        body.ReadText("text_color", changed, value => bookmark.TextColor = value);
        body.ReadFlag("enabled", changed, value => bookmark.Enabled = value);
        return body.ReadInt("order", changed, value => bookmark.Order = value)
            ?? body.ReadInt("category_id", changed, value => bookmark.CategoryId = value, 0)
            ?? body.ReadInt("group_id", changed, value => bookmark.GroupId = value, 0, GroupLevels.Max);
    }

    // ---- Categories --------------------------------------------------------------------------------------------

    private static async Task<IResult> CreateCategoryAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var body = await CompatBody.ReadAsync(http.Request);
        if (body.IsEmpty)
        {
            return OrganizrResponse.Error("no data was sent", StatusCodes.Status422UnprocessableEntity);
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var category = await BookmarkRules.NewCategoryAsync(db, cancellationToken);
            var invalid = ApplyCategory(body, category, out _)
                ?? await BookmarkRules.CheckCategoryNameAsync(db, category.Name, category.Id, cancellationToken);
            if (invalid is not null)
            {
                return invalid;
            }

            db.BookmarkCategories.Add(category);
            await BookmarkRules.KeepOneDefaultAsync(db, category, cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark-category.create", AdminAudit.Describe("Bookmark category", category.Id, category.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Category added");
    }

    private static async Task<IResult> UpdateCategoryAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        if (!await db.BookmarkCategories.AnyAsync(c => c.Id == id, cancellationToken))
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
            var category = await db.BookmarkCategories.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
            if (category is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "No category info found");
            }

            var invalid = ApplyCategory(body, category, out var changed)
                ?? (body.Has("category") ? await BookmarkRules.CheckCategoryNameAsync(db, category.Name, category.Id, cancellationToken) : null);
            if (invalid is not null)
            {
                return invalid;
            }

            await BookmarkRules.KeepOneDefaultAsync(db, category, cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark-category.update", AdminAudit.Describe("Bookmark category", category.Id, category.Name, changed));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Category info updated");
    }

    private static async Task<IResult> ReorderCategoriesAsync(HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        if ((await CompatBody.ReadAsync(http.Request)).ReadOrderList() is not { } order)
        {
            return OrganizrResponse.Error("data is empty or not in array", StatusCodes.Status422UnprocessableEntity);
        }

        var error = await AdminWrite.RunAsync(db, async () =>
        {
            await BookmarkRules.SetCategoryOrdersAsync(db, order.Items, cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark-category.reorder", $"{order.Items.Count} bookmark category(ies)");
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToCompatResult();
        }

        return order.Malformed
            ? OrganizrResponse.Error("data is malformed", StatusCodes.Status422UnprocessableEntity)
            : OrganizrResponse.Success(message: "Category Order updated");
    }

    /// <summary>The category's bookmarks are left alone (orphaned, as in Organizr) until moved to another category.</summary>
    private static async Task<IResult> DeleteCategoryAsync(int id, HttpContext http, HomePortDb db, TimeProvider time)
    {
        var cancellationToken = http.RequestAborted;
        var error = await AdminWrite.RunAsync(db, async () =>
        {
            var category = await db.BookmarkCategories.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
            if (category is null)
            {
                return new AdminError(StatusCodes.Status404NotFound, "id not found");
            }

            db.BookmarkCategories.Remove(category);
            await BookmarkRules.KeepOneDefaultAsync(db, null, cancellationToken);
            AdminAudit.Add(db, CompatCaller.From(http), time, "bookmark-category.delete", AdminAudit.Describe("Bookmark category", category.Id, category.Name));
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }, cancellationToken);
        return error?.ToCompatResult() ?? OrganizrResponse.Success(message: "Category deleted", statusCode: StatusCodes.Status204NoContent);
    }

    /// <summary>Name, default and order. <c>category_id</c> is assigned on create and never changed, because bookmarks point at it.</summary>
    private static AdminError? ApplyCategory(CompatBody body, BookmarkCategory category, out List<string> changed)
    {
        changed = [];
        body.ReadText("category", changed, value => category.Name = value ?? string.Empty);
        body.ReadFlag("default", changed, value => category.IsDefault = value);
        return body.ReadInt("order", changed, value => category.Order = value);
    }

    // ---- Rows --------------------------------------------------------------------------------------------------

    /// <summary>A bookmark in Organizr's <c>BOOKMARK-tabs</c> columns; the name escaped as Organizr stores it.</summary>
    internal static object Row(Bookmark bookmark) => new
    {
        id = bookmark.Id,
        order = bookmark.Order,
        category_id = bookmark.CategoryId,
        name = CompatRows.Escape(bookmark.Name),
        url = bookmark.Url,
        enabled = CompatRows.Bit(bookmark.Enabled),
        group_id = bookmark.GroupId,
        image = bookmark.Image,
        background_color = bookmark.BackgroundColor,
        text_color = bookmark.TextColor,
    };

    internal static object CategoryRow(BookmarkCategory category) => new
    {
        id = category.Id,
        order = category.Order,
        category = CompatRows.Escape(category.Name),
        category_id = category.CategoryId,
        @default = CompatRows.Bit(category.IsDefault),
    };
}
