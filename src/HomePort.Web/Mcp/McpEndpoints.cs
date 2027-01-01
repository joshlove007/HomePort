using System.Text;
using System.Text.Json;
using HomePort.Web.AdminApi;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using HomePort.Web.Settings;

namespace HomePort.Web.Mcp;

/// <summary>Stateless MCP over HTTP, authenticated by the admin API's bearer token and limited to reads and plans.</summary>
internal static class McpEndpoints
{
    public const string Path = "/mcp";
    private const string Version = "2026-07-28";
    private static readonly string[] Versions = [Version, "2025-11-25", "2025-06-18"];
    private static readonly UTF8Encoding HeaderUtf8 = new(false, true);
    private sealed record RpcError(int Code, string Message, object? Data = null);

    public static void MapHomePortMcp(this IEndpointRouteBuilder app)
    {
        app.MapMethods(Path, ["GET", "POST"], HandleAsync)
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(AgentAuth.Scheme).RequireAuthenticatedUser())
            .WithMetadata(new AdminApiAccess(AgentScopes.AnyToken, OwnWaters.Identity.GroupLevels.Admin, AdminRisk.Normal))
            .RequireRateLimiting(AdminApiRateLimits.Policy)
            .ExcludeFromDescription();
    }

    private static async Task<IResult> HandleAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (http.Request.Headers.Origin is { Count: > 0 } origin &&
            (!Uri.TryCreate(origin.ToString(), UriKind.Absolute, out var uri) ||
             !string.Equals(HostNames.Ascii(uri.Host), http.Request.HostName(), StringComparison.OrdinalIgnoreCase) ||
             uri.Port != (http.Request.Host.Port ?? (http.Request.IsHttps ? 443 : 80)) ||
             !string.Equals(uri.Scheme, http.Request.Scheme, StringComparison.OrdinalIgnoreCase)))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (HttpMethods.IsGet(http.Request.Method))
        {
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }

        if (AgentAuth.CallFor(http) is not { IsToken: true } call)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        // A Logbook sender's token works on the Logbook routes only (docs/logbook-events.md §5.1).
        if (call.Allows(AgentScopes.LogbookWrite) && AgentAuth.CallerFrom(http.User) is { } sender)
        {
            const string Refused = "A logbook:write token only works on the Logbook routes.";
            await AdminApiRefusals.RecordAsync(http, sender, Refused);
            return AdminProblem.Result(StatusCodes.Status403Forbidden, "auth.scope", Refused);
        }

        call = call with { Via = new AdminVia(AdminVia.Mcp, call.Via.TokenId, call.Via.TokenName) };
        if (await GateApiEndpoints.ReadTextAsync(http.Request, GateApiEndpoints.MaxBodyLength, cancellationToken) is not { } text)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        JsonElement request;
        try
        {
            using var json = JsonDocument.Parse(text);
            request = json.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Rpc(null, error: new(-32700, "Invalid JSON."));
        }

        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
        {
            return Rpc(null, error: new(-32600, "An MCP request needs a method."));
        }

        var id = request.TryGetProperty("id", out var value) ? value : (JsonElement?)null;
        var parameters = request.TryGetProperty("params", out var args) && args.ValueKind == JsonValueKind.Object ? args : default;
        var name = method.GetString()!;
        var header = http.Request.Headers["MCP-Protocol-Version"].ToString();
        var meta = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("_meta", out var m) && m.ValueKind == JsonValueKind.Object
            ? String(m, "io.modelcontextprotocol/protocolVersion") : null;
        if (header.Length > 0 && meta is not null && !string.Equals(header, meta, StringComparison.Ordinal))
        {
            return Rpc(id, error: new(-32020, "The protocol version in the header and body must match."), status: StatusCodes.Status400BadRequest);
        }

        var version = header.Length > 0 ? header : meta;
        if (version is not null && !Versions.Contains(version, StringComparer.Ordinal))
        {
            return Rpc(id, error: new(-32022, "Unsupported protocol version.", new { supported = Versions, requested = version }), status: StatusCodes.Status400BadRequest);
        }

        if (version is null && name != "initialize" && id is not null)
        {
            return Rpc(id, error: new(-32022, "An MCP-Protocol-Version header is required.", new { supported = Versions, requested = "2025-03-26" }), status: StatusCodes.Status400BadRequest);
        }

        var legacyInitialize = name == "initialize" && String(parameters, "protocolVersion") is { } requestedVersion && requestedVersion != Version &&
            Versions.Contains(requestedVersion, StringComparer.Ordinal);
        if (version == Version && !legacyInitialize && !HeadersMatch(http, name, parameters))
        {
            return Rpc(id, error: new(-32020, "Required MCP headers are missing, malformed or do not match the request body."), status: StatusCodes.Status400BadRequest);
        }

        if (id is null && name.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return Results.Accepted();
        }

        switch (name)
        {
            case "server/discover":
                return Rpc(id, new
                {
                    supportedVersions = Versions,
                    capabilities = new { tools = new { listChanged = false }, resources = new { subscribe = false, listChanged = false } },
                    _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/serverInfo"] = new { name = "HomePort", version = HomePortVersion.Text } },
                    instructions = "Start with homeport_overview. Read with homeport_get and propose changes with homeport_plan; only an Admin applies or approves.",
                });
            case "initialize":
                var requested = String(parameters, "protocolVersion");
                return Rpc(id, new
                {
                    protocolVersion = requested is not null && Versions.Contains(requested, StringComparer.Ordinal) ? requested : Version,
                    capabilities = new { tools = new { listChanged = false }, resources = new { subscribe = false, listChanged = false } },
                    serverInfo = new { name = "HomePort", version = HomePortVersion.Text },
                });
            case "ping":
                return Rpc(id, new { });
            case "tools/list":
                return Rpc(id, new { tools = McpTools.Tools });
            case "resources/list":
                return Rpc(id, new { resources = new[] { new { uri = "homeport://docs/agents", name = "HomePort agent guide", mimeType = "text/plain" } } });
            case "resources/read":
                return String(parameters, "uri") == "homeport://docs/agents"
                    ? Rpc(id, new { contents = new[] { new { uri = "homeport://docs/agents", mimeType = "text/plain", text = McpTools.Guide() } } })
                    : Rpc(id, error: new(-32602, "Unknown resource."));
            case "tools/call":
                if (String(parameters, "name") is not { } tool)
                {
                    return Rpc(id, error: new(-32602, "A tool name is required."));
                }

                var arguments = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
                var scope = McpTools.Scope(tool);
                if (scope is null)
                {
                    return Rpc(id, error: new(-32601, "Unknown tool."));
                }

                if (!call.Allows(scope))
                {
                    await AdminApiRefusals.RecordAsync(http, AgentAuth.CallerFrom(http.User)!, $"MCP {tool}: missing {scope}", AdminVia.Mcp);
                    return Rpc(id, error: new(-32001, $"This token doesn't have the {scope} scope."), status: StatusCodes.Status403Forbidden);
                }

                var (data, error) = await McpTools.CallAsync(tool, arguments, call, cancellationToken);
                if (error is not null)
                {
                    if (error.StartsWith("This path needs", StringComparison.Ordinal))
                    {
                        await AdminApiRefusals.RecordAsync(http, AgentAuth.CallerFrom(http.User)!, $"MCP {tool}: {error}", AdminVia.Mcp);
                    }

                    return Rpc(id, new { isError = true, content = new[] { new { type = "text", text = error } }, structuredContent = new { error } });
                }

                if (McpTools.Read(tool))
                {
                    var area = tool == "homeport_get" ? McpTools.Area(String(arguments, "path")) : tool;
                    http.RequestServices.GetRequiredService<AdminApiReads>().Note(AgentAuth.CallerFrom(http.User)!, "mcp." + area, AdminVia.Mcp);
                }

                return Rpc(id, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(data, JsonSerializerOptions.Web) } }, structuredContent = new { data, untrusted = McpTools.Untrusted(tool) } });
            default:
                return Rpc(id, error: new(-32601, "Unknown MCP method."));
        }
    }

    internal static string? String(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool HeadersMatch(HttpContext http, string method, JsonElement parameters)
    {
        if (http.Request.Headers["Mcp-Method"].Count != 1 || http.Request.Headers["Mcp-Method"].ToString() != method)
        {
            return false;
        }

        var field = method switch { "tools/call" or "prompts/get" => "name", "resources/read" => "uri", _ => null };
        if (field is null)
        {
            return true;
        }

        var body = String(parameters, field);
        return body is not null && http.Request.Headers["Mcp-Name"].Count == 1 && DecodeName(http.Request.Headers["Mcp-Name"].ToString()) == body;
    }

    private static string? DecodeName(string value)
    {
        const string prefix = "=?base64?";
        const string suffix = "?=";
        if (value.StartsWith(prefix, StringComparison.Ordinal) && value.EndsWith(suffix, StringComparison.Ordinal))
        {
            if (value.Length < prefix.Length + suffix.Length)
            {
                return null;
            }

            var encoded = value[prefix.Length..^suffix.Length];
            try
            {
                return HeaderUtf8.GetString(Convert.FromBase64String(encoded));
            }
            catch (FormatException)
            {
                return null;
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }

        return value.Length > 0 && value.All(c => c is >= ' ' and <= '~' or '\t') && !char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[^1]) ? value : null;
    }

    private static IResult Rpc(JsonElement? id, object? result = null, RpcError? error = null, int status = StatusCodes.Status200OK)
    {
        var response = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id };
        if (error is not null)
        {
            response["error"] = error.Data is null ? new { code = error.Code, message = error.Message } : (object)new { code = error.Code, message = error.Message, data = error.Data };
        }
        else
        {
            var payload = new Dictionary<string, object?> { ["resultType"] = "complete" };
            if (result is not null)
            {
                foreach (var property in JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web).EnumerateObject())
                {
                    payload[property.Name] = property.Value.Clone();
                }
            }

            response["result"] = payload;
        }

        return Results.Json(response, statusCode: status);
    }
}
