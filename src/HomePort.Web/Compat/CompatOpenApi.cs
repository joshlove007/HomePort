using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomePort.Web.AdminApi;
using HomePort.Web.Gate;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace HomePort.Web.Compat;

/// <summary>The lowest-privileged group level a compat route lets in (0 is Admin), for its OpenAPI operation.</summary>
internal sealed record CompatGroupLevel(int MaxLevel);

/// <summary>Query parameters a compat route reads from the request, for its OpenAPI operation.</summary>
internal sealed record CompatQuery(IReadOnlyList<string> Names);

/// <summary>
/// The Organizr-compatible routes' OpenAPI document at <c>/openapi/compat.json</c>, served like the admin API's
/// (<see cref="AdminApiOpenApi"/>). The handlers read their own bodies, so it lists routes, parameters and levels, not
/// request or response schemas.
/// </summary>
internal static partial class CompatOpenApi
{
    public const string DocumentName = "compat";

    public static TBuilder WithCompatQuery<TBuilder>(this TBuilder builder, params string[] names)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new CompatQuery(names));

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
            AddForwardAuth(document);
            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            if (context.Description.ActionDescriptor.EndpointMetadata.OfType<CompatGroupLevel>().LastOrDefault() is { } level)
            {
                operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
                operation.Extensions["x-homeport-group"] = new JsonNodeExtension(JsonValue.Create(level.MaxLevel));
            }

            // Handlers that read a route value from the request rather than take it still need it declared.
            AddPathParameters(operation, context.Description.RelativePath!);
            AddQueryParameters(operation, context.Description.ActionDescriptor.EndpointMetadata.OfType<CompatQuery>().SelectMany(q => q.Names));

            // Grouped by the first part of the path: tabs, users, homepage...
            var area = context.Description.RelativePath![prefix.Length..].Split('/')[0];
            operation.Tags = new HashSet<OpenApiTagReference> { new(area.Length > 0 ? area : "status", context.Document) };
            return Task.CompletedTask;
        });
    });

    private static void AddForwardAuth(OpenApiDocument document)
    {
        foreach (var pattern in ForwardAuthEndpoints.CompatPatterns)
        {
            var operation = new OpenApiOperation
            {
                Summary = "Forward auth for a reverse proxy, with any method: 200 lets the request through.",
                Tags = new HashSet<OpenApiTagReference> { new("auth", document) },
                Responses = new OpenApiResponses
                {
                    ["200"] = new OpenApiResponse { Description = "Allowed" },
                    ["401"] = new OpenApiResponse { Description = "Refused" },
                },
            };
            AddPathParameters(operation, pattern);
            AddQueryParameters(operation, ["group", "whitelist", "blacklist"]);
            document.Paths[pattern] = new OpenApiPathItem { Operations = new Dictionary<HttpMethod, OpenApiOperation> { [HttpMethod.Get] = operation } };
        }
    }

    private static void AddPathParameters(OpenApiOperation operation, string path)
    {
        foreach (var name in Placeholder().Matches(path).Select(m => m.Groups[1].Value))
        {
            if (operation.Parameters?.Any(p => p.In == ParameterLocation.Path && p.Name == name) != true)
            {
                (operation.Parameters ??= []).Add(new OpenApiParameter
                {
                    Name = name, In = ParameterLocation.Path, Required = true, Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                });
            }
        }
    }

    private static void AddQueryParameters(OpenApiOperation operation, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            (operation.Parameters ??= []).Add(new OpenApiParameter
            {
                Name = name, In = ParameterLocation.Query, Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });
        }
    }

    [GeneratedRegex(@"\{\*{0,2}([^{}:?=]+)")]
    private static partial Regex Placeholder();
}
