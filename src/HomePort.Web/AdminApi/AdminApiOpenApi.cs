using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace HomePort.Web.AdminApi;

/// <summary>
/// The admin API's OpenAPI document at <c>/openapi/v1.json</c> (Microsoft.AspNetCore.OpenApi), for Admins, Co-Admins and
/// tokens with <c>read</c>. Only <c>/api/admin/v1</c> routes are in it (never <c>/api/v2</c>, pages or internal routes).
/// Every operation says what it needs: <c>x-homeport-scope</c> and <c>x-homeport-risk</c>.
/// </summary>
internal static class AdminApiOpenApi
{
    public const string DocumentName = "v1";
    public const string Path = "/openapi/{documentName}.json";
    private const string BearerScheme = "bearer";
    private const string SetupScheme = "setupToken";

    public static void AddAdminApiOpenApi(this IServiceCollection services) => services.AddOpenApi(DocumentName, options =>
    {
        options.ShouldInclude = description =>
            description.RelativePath?.StartsWith(AdminApiEndpoints.BasePath.TrimStart('/') + "/", StringComparison.OrdinalIgnoreCase) == true &&
            description.ActionDescriptor.EndpointMetadata.Any(m => m is AdminApiAccess or SetupEndpoints.SetupOnly);

        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "HomePort admin API",
                Version = "v1",
                Description = "HomePort's own admin API, for scripts and AI agents. Send an API token as Authorization: Bearer hp_... " +
                              "Each operation's x-homeport-scope names the scope a token needs; x-homeport-risk High ones also need admin:high. " +
                              "Errors are RFC 9457 problem details with a stable code. See https://github.com/joshlove007/HomePort/blob/main/docs/admin-api.md",
            };
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
            document.Components.SecuritySchemes[BearerScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = BearerScheme,
                BearerFormat = "HomePort API token (hp_...)",
                Description = "An API token from Admin > API tokens (\"For an AI agent\"), admin create-token, or the setup call.",
            };
            document.Components.SecuritySchemes[SetupScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = BearerScheme,
                BearerFormat = "HomePort setup token (hps_...)",
                Description = "The one-time setup token of a fresh install, from the container log or <data>/setup-token. Only for the setup call.",
            };
            document.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(BearerScheme, document)] = [] }];
            return Task.CompletedTask;
        });

        options.AddOperationTransformer((operation, context, _) =>
        {
            var metadata = context.Description.ActionDescriptor.EndpointMetadata;
            operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);
            if (metadata.OfType<AdminApiAccess>().LastOrDefault() is { } access)
            {
                operation.Extensions["x-homeport-scope"] = new JsonNodeExtension(JsonValue.Create(access.Scope));
                operation.Extensions["x-homeport-risk"] = new JsonNodeExtension(JsonValue.Create(access.Risk.ToString()));
                if (access.Or.Count > 0)
                {
                    operation.Extensions["x-homeport-scope-or"] = new JsonNodeExtension(new JsonArray([.. access.Or.Select(scope => JsonValue.Create(scope))]));
                }
            }
            else if (metadata.OfType<SetupEndpoints.SetupOnly>().Any())
            {
                operation.Extensions["x-homeport-scope"] = new JsonNodeExtension(JsonValue.Create("setup token (hps_...)"));
                operation.Extensions["x-homeport-risk"] = new JsonNodeExtension(JsonValue.Create(nameof(AdminRisk.High)));
                operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(SetupScheme, context.Document)] = [] }];
            }

            return Task.CompletedTask;
        });
    });

    /// <summary>Serves the document to callers with <c>read</c> (and Admin or Co-Admin sessions), rate limited like reads.</summary>
    public static void MapAdminApiOpenApi(this IEndpointRouteBuilder app) =>
        app.MapOpenApi(Path).RequireAdminApi(AgentScopes.Read);
}
