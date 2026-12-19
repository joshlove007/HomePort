using System.Globalization;
using HomePort.Data;
using HomePort.Web.Compat;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plugins;

/// <summary>Shared pieces of the plugins' Organizr-compatible routes.</summary>
internal static class PluginCompat
{
    /// <summary>
    /// <see cref="CompatFormKey"/> only covers POST. PUT, DELETE and GETs that change something (a run) must come from
    /// HomePort's own pages too, or from a script without browser origin headers (the API key): the compat cookie is
    /// SameSite=None, so another site could send it.
    /// </summary>
    public static TBuilder RequireSameOrigin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter((context, next) =>
            CompatFormKey.IsSameOrigin(context.HttpContext.Request)
                ? next(context)
                : ValueTask.FromResult<object?>(CompatFormKey.NotAuthorized(context.HttpContext.Request)));

    /// <summary>
    /// While a plugin is off its routes do nothing and answer the default envelope (200, data null), as the Bookmarks
    /// routes do (docs/spec/api/plugins.md).
    /// </summary>
    public static RouteGroupBuilder RequirePlugin(this RouteGroupBuilder group, Func<HttpContext, Task<bool>> isEnabled)
    {
        group.AddEndpointFilter(async (context, next) =>
            await isEnabled(context.HttpContext) ? await next(context) : OrganizrResponse.Success());
        return group;
    }

    /// <summary>Organizr's date format, <c>YYYY-MM-DD HH:MM:SS</c> (UTC).</summary>
    public static string? Date(DateTime? time) => time?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // ---- Settings forms (the shape of GET /plugins/speedtest/settings) ---------------------------------------

    public static object Switch(string name, string label, bool value) => new { type = "switch", name, label, value };

    public static object Input(string name, string label, string? value) => new { type = "input", name, label, value = value ?? string.Empty };

    public static object Number(string name, string label, int value) =>
        new { type = "number", name, label, value = value.ToString(CultureInfo.InvariantCulture) };

    public static object GroupSelect(string name, string label, int value, IEnumerable<object> groups) =>
        new { type = "select", name, label, value = value.ToString(CultureInfo.InvariantCulture), options = groups };

    public static async Task<List<object>> GroupOptionsAsync(HomePortDb db, CancellationToken cancellationToken) =>
        (await db.Groups.AsNoTracking().OrderBy(g => g.Id).Select(g => new { name = g.Name, value = g.Id }).ToListAsync(cancellationToken))
            .Cast<object>().ToList();

    public static IResult Form(params object[] options) => OrganizrResponse.Success(new Dictionary<string, object> { ["Options"] = options });
}
