using System.Text.Json.Nodes;
using HomePort.Web.AdminApi;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace HomePort.Web.Compat;

/// <summary>The lowest-privileged group level a compat route lets in (0 is Admin), for its OpenAPI operation.</summary>
internal sealed record CompatGroupLevel(int MaxLevel);

/// <summary>
/// The Organizr-compatible routes' OpenAPI document at <c>/openapi/compat.json</c>, served like the admin API's
/// (<see cref="AdminApiOpenApi"/>). The handlers read their own bodies, so it lists routes, parameters and levels, not
/// request or response schemas.
/// </summary>
internal static class CompatOpenApi
{
    public const string DocumentName = "compat";

    public static void AddCompatOpenApi(this IServiceCollection services) => services.AddOpenApi(DocumentName, options =>
    {
        var prefix = CompatEndpoints.BasePath.TrimStart('/') + "/";
        options.ShouldInclude = description => description.RelativePath?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true;

        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "HomePort Organizr-compatible API",
                Version = "v2",
                Description = "Organizr's /api/v2 routes, for apps and scripts written for Organizr. Use a session cookie or an API " +
                              "token (Authorization: Bearer hp_... or the Token header). Bodies are forms or JSON; answers use Organizr's " +
                              "{ \"response\": { \"result\", \"message\", \"data\" } } envelope. x-homeport-group is the group level a caller " +
                              "needs or better (0 is Admin). New scripts should use the admin API (/openapi/v1.json). " +
                              "See https://github.com/joshlove007/HomePort/blob/main/docs/spec/api/index.md",
            };
            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor.EndpointMetadata.OfType<CompatGroupLevel>().LastOrDefault() is { } level)
            {
                operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
                operation.Extensions["x-homeport-group"] = new JsonNodeExtension(JsonValue.Create(level.MaxLevel));
            }

            // Grouped by the first part of the path: tabs, users, homepage...
            var area = context.Description.RelativePath![prefix.Length..].Split('/')[0];
            operation.Tags = new HashSet<OpenApiTagReference> { new(area.Length > 0 ? area : "status", context.Document) };
            return Task.CompletedTask;
        });
    });
}
