using System.Security.Cryptography;
using System.Text;
using HomePort.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.AdminApi;

/// <summary>
/// <c>Idempotency-Key</c> for the admin API's <c>POST</c>s (<c>.WithIdempotency()</c>): HomePort keeps the key, a hash
/// of the request and the answer for <see cref="Lifetime"/>, per caller. The same key with the same request gets the
/// stored answer again (marked <c>Idempotency-Replayed: true</c>) without running anything; with another request it's
/// <c>422</c>; while the first is still running, <c>409</c>. The change's own commit marks the key used
/// (<see cref="NoteChangeAsync"/>), and the answer is stored before it's sent, so neither a dropped connection nor a
/// failure after the change lets a retry make it again. Answers of <c>5xx</c>, and refusals because
/// the caller's rights ended meanwhile (<see cref="Admin.SaveCheck"/>), aren't kept, so a retry of a request that
/// changed nothing runs again. Only for endpoints whose answer carries no secret, since the answer is stored. See
/// docs/admin-api.md#idempotency.
/// </summary>
internal static class Idempotency
{
    public const string Header = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotency-Replayed";
    public const int KeyLimit = 100;

    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>The stored status of a key whose change is committed but whose answer isn't stored (yet).</summary>
    private const int Changed = 0;

    /// <summary>The key of the request running on this flow, for <see cref="NoteChangeAsync"/>; null outside one.</summary>
    private static readonly AsyncLocal<(string Caller, string Key)?> Running = new();

    /// <summary>SQLite's SQLITE_CONSTRAINT: here, the unique index on the caller and the key.</summary>
    private const int SqliteConstraint = 19;

    /// <summary>Marks an endpoint as taking the header (the middleware buffers its body so it can be hashed).</summary>
    internal sealed class Marker
    {
        public static Marker Instance { get; } = new();

        /// <summary>
        /// For a body that can hold a password: only the path is hashed, which says what changes. A refusal isn't kept, since
        /// the same key may come again with the password.
        /// </summary>
        public static Marker WithoutBody { get; } = new() { SkipsBody = true };

        public bool SkipsBody { get; private init; }
    }

    public static TBuilder WithIdempotency<TBuilder>(this TBuilder builder, bool hashBody = true)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(hashBody ? Marker.Instance : Marker.WithoutBody);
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
                return Repeated(stored, hash);
            }

            db.IdempotencyKeys.Add(new IdempotencyKey { Caller = caller.Key, Key = key, RequestHash = hash, Created = now, Expires = now + Lifetime });
            try
            {
                await db.SaveChangesAsync(http.RequestAborted);
            }
            catch (DbUpdateException exception) when (exception.InnerException is SqliteException { SqliteErrorCode: SqliteConstraint })
            {
                // The same key arrived twice at once; the other request is the one that runs.
                return InProgress();
            }
        }

        var kept = false;
        try
        {
            Running.Value = (caller.Key, key);
            var result = await next(context);
            Running.Value = null;

            var (status, body) = await RenderAsync(http, result as IResult ?? TypedResults.Json(result));
            if (!Admin.SaveCheck.Refused(http) && status < (SkipsBody(http) ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError))
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
                await db.IdempotencyKeys.Where(k => k.Caller == caller.Key && k.Key == key).ExecuteUpdateAsync(k => k
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.Body, body.Length == 0 ? null : Encoding.UTF8.GetString(body))
                    .SetProperty(x => x.ContentType, Limit(http.Response.ContentType, 100))
                    .SetProperty(x => x.Location, Limit(http.Response.Headers.Location.ToString(), 500))
                    .SetProperty(x => x.ETag, Limit(http.Response.Headers.ETag.ToString(), 100)), CancellationToken.None);
                kept = true;
            }

            // Only now, with the answer stored, does it go out: a retry after a dropped connection gets it again.
            await http.Response.Body.WriteAsync(body, http.RequestAborted);
            return Results.Empty;
        }
        finally
        {
            if (!kept)
            {
                // Unless the change was committed (then the key stays, and a retry is told so), the key is free again.
                await using var scope = services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<HomePortDb>().IdempotencyKeys
                    .Where(k => k.Caller == caller.Key && k.Key == key && k.Status == null)
                    .ExecuteDeleteAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Called by <see cref="Admin.AdminWrite"/> just before it commits a change. In a request with an idempotency key,
    /// marks the key in that same commit, so whatever happens after (a failure, a dropped connection), a retry never
    /// makes the change again.
    /// </summary>
    internal static async Task NoteChangeAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        if (Running.Value is not { } running)
        {
            return;
        }

        var (caller, key) = running;
        await db.IdempotencyKeys.Where(k => k.Caller == caller && k.Key == key && k.Status == null)
            .ExecuteUpdateAsync(k => k.SetProperty(x => x.Status, Changed), cancellationToken);
    }

    /// <summary>The answer to a key that was used before: the stored answer, or why there's none.</summary>
    private static IResult Repeated(IdempotencyKey stored, string hash)
    {
        if (stored.RequestHash != hash)
        {
            return AdminProblem.Result(StatusCodes.Status422UnprocessableEntity, "idempotency.key-reused",
                "This Idempotency-Key was used for a different request. Use a new key for a new request.");
        }

        if (stored.Status is null)
        {
            return InProgress();
        }

        if (stored.Status == Changed)
        {
            return AdminProblem.Result(StatusCodes.Status409Conflict, "idempotency.answer-lost",
                "The request with this Idempotency-Key made its change, but its answer was lost. Read what it changed instead of sending it again.");
        }

        return new Replay(stored);
    }

    private static IResult InProgress() => AdminProblem.Result(StatusCodes.Status409Conflict, "idempotency.in-progress",
        "The first request with this Idempotency-Key is still running. Try again in a moment.");

    private static bool SkipsBody(HttpContext http) => http.GetEndpoint()?.Metadata.GetMetadata<Marker>()?.SkipsBody == true;

    // The method, the matched path and the body: a retry sends exactly the same.
    private static async Task<string> HashAsync(HttpContext http)
    {
        var body = http.Request.Body;
        body.Position = 0;
        using var copy = new MemoryStream();
        if (!SkipsBody(http))
        {
            await body.CopyToAsync(copy, http.RequestAborted);
        }

        body.Position = 0;
        var head = Encoding.UTF8.GetBytes($"{http.Request.Method}\n{http.Request.Path}{http.Request.QueryString}\n");
        return Convert.ToHexStringLower(SHA256.HashData([.. head, .. copy.ToArray()]));
    }

    /// <summary>Runs the answer into a buffer, without sending it: the stored copy is exactly what the caller gets.</summary>
    private static async Task<(int Status, byte[] Body)> RenderAsync(HttpContext http, IResult answer)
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

        return (http.Response.StatusCode, buffer.ToArray());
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
