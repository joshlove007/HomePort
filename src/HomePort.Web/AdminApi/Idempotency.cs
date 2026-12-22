using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.AdminApi;

/// <summary>
/// <c>Idempotency-Key</c> for the admin API's <c>POST</c>s (<c>.WithIdempotency()</c>): HomePort keeps the key, a hash
/// of the request and the answer for <see cref="Lifetime"/>, per caller. The same key with the same request gets the
/// stored answer again (marked <c>Idempotency-Replayed: true</c>) without running anything; with another request it's
/// <c>422</c>; while the first is still running, <c>409</c>. Answers of <c>5xx</c> aren't kept, so a retry runs again.
/// Only for endpoints whose answer carries no secret, since the answer is stored. See docs/admin-api.md#idempotency.
/// </summary>
internal static class Idempotency
{
    public const string Header = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotency-Replayed";
    public const int KeyLimit = 100;

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>Marks an endpoint as taking the header (the middleware buffers its body so it can be hashed).</summary>
    internal sealed class Marker
    {
        public static Marker Instance { get; } = new();
    }

    public static TBuilder WithIdempotency<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(Marker.Instance);
        builder.AddEndpointFilter(RunAsync);
        return builder;
    }

    /// <summary>Lets the body be read again after binding, for the hash. Called by the admin API's middleware.</summary>
    internal static void PrepareRequest(HttpContext http)
    {
        if (http.Request.Headers.ContainsKey(Header) && http.GetEndpoint()?.Metadata.GetMetadata<Marker>() is not null)
        {
            http.Request.EnableBuffering();
        }
    }

    private static async ValueTask<object?> RunAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var key = http.Request.Headers[Header].ToString();
        if (key.Length == 0)
        {
            return await next(context);
        }

        if (key.Length > KeyLimit || key.Any(c => c is < '!' or > '~') || AgentAuth.CallerFrom(http.User) is not { } caller || !http.Request.Body.CanSeek)
        {
            return AdminProblem.Result(StatusCodes.Status400BadRequest, "idempotency.key-invalid",
                $"Send an Idempotency-Key of 1 to {KeyLimit} printable characters without spaces (a UUID is ideal).");
        }

        var hash = await HashAsync(http);
        var services = http.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var now = http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            await db.IdempotencyKeys.Where(k => k.Expires <= now).ExecuteDeleteAsync(http.RequestAborted);
            var stored = await db.IdempotencyKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Caller == caller.Key && k.Key == key, http.RequestAborted);
            if (stored is not null)
            {
                return stored.RequestHash != hash
                    ? AdminProblem.Result(StatusCodes.Status422UnprocessableEntity, "idempotency.key-reused",
                        "This Idempotency-Key was used for a different request. Use a new key for a new request.")
                    : stored.Status is null
                        ? AdminProblem.Result(StatusCodes.Status409Conflict, "idempotency.in-progress",
                            "The first request with this Idempotency-Key is still running. Try again in a moment.")
                        : new Replay(stored);
            }

            db.IdempotencyKeys.Add(new IdempotencyKey { Caller = caller.Key, Key = key, RequestHash = hash, Created = now, Expires = now + Lifetime });
            try
            {
                await db.SaveChangesAsync(http.RequestAborted);
            }
            catch (DbUpdateException)
            {
                // The same key arrived twice at once; the other request is the one that runs.
                return AdminProblem.Result(StatusCodes.Status409Conflict, "idempotency.in-progress",
                    "The first request with this Idempotency-Key is still running. Try again in a moment.");
            }
        }

        var completed = false;
        try
        {
            var result = await next(context);
            var answer = result as IResult ?? TypedResults.Json(result);
            var (status, body) = await CaptureAsync(http, answer);
            completed = status < StatusCodes.Status500InternalServerError;
            if (completed)
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
                await db.IdempotencyKeys.Where(k => k.Caller == caller.Key && k.Key == key).ExecuteUpdateAsync(k => k
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.Body, body)
                    .SetProperty(x => x.ContentType, Limit(http.Response.ContentType, 100))
                    .SetProperty(x => x.Location, Limit(http.Response.Headers.Location.ToString(), 500))
                    .SetProperty(x => x.ETag, Limit(http.Response.Headers.ETag.ToString(), 100)), CancellationToken.None);
            }

            return Results.Empty;
        }
        finally
        {
            if (!completed)
            {
                await using var scope = services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<HomePortDb>().IdempotencyKeys
                    .Where(k => k.Caller == caller.Key && k.Key == key && k.Status == null)
                    .ExecuteDeleteAsync(CancellationToken.None);
            }
        }
    }

    // The method, the matched path and the body: a retry sends exactly the same.
    private static async Task<string> HashAsync(HttpContext http)
    {
        var body = http.Request.Body;
        body.Position = 0;
        using var copy = new MemoryStream();
        await body.CopyToAsync(copy, http.RequestAborted);
        body.Position = 0;
        var head = Encoding.UTF8.GetBytes($"{http.Request.Method}\n{http.Request.Path}{http.Request.QueryString}\n");
        return Convert.ToHexStringLower(SHA256.HashData([.. head, .. copy.ToArray()]));
    }

    /// <summary>Runs the answer into a buffer, then sends it on: the stored copy is exactly what the caller got.</summary>
    private static async Task<(int Status, string? Body)> CaptureAsync(HttpContext http, IResult answer)
    {
        var original = http.Response.Body;
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try
        {
            await answer.ExecuteAsync(http);
        }
        finally
        {
            http.Response.Body = original;
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, http.RequestAborted);
        return (http.Response.StatusCode, buffer.Length == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static string? Limit(string? value, int length) =>
        string.IsNullOrEmpty(value) ? null : value.Length > length ? value[..length] : value;

    private sealed class Replay(IdempotencyKey stored) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = stored.Status!.Value;
            response.Headers[ReplayedHeader] = "true";
            if (stored.Location is { } location)
            {
                response.Headers.Location = location;
            }

            if (stored.ETag is { } etag)
            {
                response.Headers.ETag = etag;
            }

            if (stored.Body is { } body)
            {
                response.ContentType = stored.ContentType;
                await response.WriteAsync(body, httpContext.RequestAborted);
            }
        }
    }
}
