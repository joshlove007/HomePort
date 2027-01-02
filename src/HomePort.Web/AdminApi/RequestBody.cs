using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.ApiTokens;
using HomePort.Web.Compat;
using HomePort.Web.Mcp;

namespace HomePort.Web.AdminApi;

/// <summary>
/// The body of a request that may change something, read through here whichever way its endpoint reads it: on an API it
/// must arrive within a time limit (<see cref="Limit"/>, <see cref="CompatLimit"/>), and when it's all there the caller is
/// checked again (<see cref="SaveCheck"/>), so nothing that follows runs for somebody who meanwhile may not.
/// </summary>
internal sealed class RequestBody(HttpContext http, Stream inner, TimeSpan? limit) : Stream
{
    /// <summary>How long a body sent to the admin API or MCP may take, from the first read. They're at most a few hundred kilobytes.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>The same on <c>/api/v2</c>, which also takes pictures.</summary>
    public static readonly TimeSpan CompatLimit = TimeSpan.FromMinutes(2);

    private CancellationTokenSource? _deadline;
    private bool _checked;
    private ReadOnlyMemory<byte> _ahead;

    /// <summary>Why reading stopped, when it was one of the two reasons above, or that it can't be read (<see cref="Refuse"/>).</summary>
    public AdminError? Refusal { get; private set; }

    /// <summary>Thrown from the read, so the endpoint stops where it is; <see cref="AnswerAsync"/> then answers.</summary>
    internal sealed class RefusedException(AdminError refusal) : BadHttpRequestException(refusal.Message, refusal.Status);

    /// <summary>Puts this around the request's body. Null when it has nothing to do.</summary>
    public static RequestBody? Attach(HttpContext http)
    {
        // Signing out must work whatever became of the session.
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) || http.GetEndpoint() is null ||
            SaveCheck.IsPageConnection(http) || http.Request.Path == Auth.SignOutEndpoints.SignOutPath)
        {
            return null;
        }

        TimeSpan? limit = IsAdminApi(http) ? Limit : ApiTokenScopes.IsApiRequest(http) ? CompatLimit : null;
        var body = new RequestBody(http, http.Request.Body, limit);
        http.Request.Body = body;
        http.Response.RegisterForDispose(body);
        return body;
    }

    private static bool IsAdminApi(HttpContext http) =>
        http.Request.Path.StartsWithSegments(AdminApiEndpoints.BasePath) || http.Request.Path.StartsWithSegments(McpEndpoints.Path);

    /// <summary>The refusal in the words of the route it's for.</summary>
    public async Task AnswerAsync()
    {
        http.Response.Clear();
        if (IsAdminApi(http))
        {
            if (AgentAuth.CallerFrom(http.User) is { IsToken: true } token && Refusal!.Status != StatusCodes.Status408RequestTimeout)
            {
                await AdminApiRefusals.RecordAsync(http, token, Refusal.Message);
            }

            await Refusal!.ToProblem().ExecuteAsync(http);
        }
        else if (ApiTokenScopes.IsApiRequest(http))
        {
            await Refusal!.ToCompatResult().ExecuteAsync(http);
        }
        else
        {
            await Results.Text(Refusal!.Status == StatusCodes.Status400BadRequest ? Refusal.Message : SaveCheck.PageMessage, statusCode: Refusal.Status).ExecuteAsync(http);
        }
    }

    /// <summary>
    /// The start of the body up to where something else than <paramref name="blanks"/> comes, or all of it when nothing does. It's still
    /// there for whoever reads the body after this, except for blanks that fill the buffer: those are dropped, so any number may come first.
    /// </summary>
    public async Task<ReadOnlyMemory<byte>> PeekAsync(ReadOnlyMemory<byte> blanks, CancellationToken cancellationToken)
    {
        var start = new byte[4096];
        var length = 0;
        int read;
        while (!start.AsSpan(0, length).ContainsAnyExcept(blanks.Span) && (read = await ReadAsync(start.AsMemory(length == start.Length ? 0 : length), cancellationToken)) > 0)
        {
            length = length == start.Length ? read : length + read;
        }

        return _ahead = start.AsMemory(0, length);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Refusal is null && _ahead.Length > 0 && buffer.Length > 0)
        {
            var ready = Math.Min(buffer.Length, _ahead.Length);
            _ahead[..ready].CopyTo(buffer);
            _ahead = _ahead[ready..];
            return ready;
        }

        if (Refusal is { } before)
        {
            throw new RefusedException(before);
        }

        int read;
        if (limit is { } allowed)
        {
            _deadline ??= new CancellationTokenSource(allowed, http.RequestServices.GetRequiredService<TimeProvider>());
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _deadline.Token);
            try
            {
                either.Token.ThrowIfCancellationRequested();
                read = await inner.ReadAsync(buffer, either.Token);
            }
            catch (OperationCanceledException) when (_deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw Refused(new AdminError(StatusCodes.Status408RequestTimeout, "The body took too long to arrive. Send the request again.", Code: "request.timeout"));
            }
        }
        else
        {
            read = await inner.ReadAsync(buffer, cancellationToken);
        }

        if (read == 0 && buffer.Length > 0 && !_checked)
        {
            _checked = true;
            // A scope of its own: the endpoint's database context may be in use.
            await using var scope = http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            if (await SaveCheck.RefusalAsync(http, scope.ServiceProvider.GetRequiredService<HomePortDb>(), cancellationToken) is { } refusal)
            {
                throw Refused(refusal);
            }
        }

        return read;
    }

    /// <summary>To throw when what was sent can't be read, so nothing goes on with a part of it or none.</summary>
    public static RefusedException Refuse(HttpRequest request, AdminError unreadable) =>
        request.Body is RequestBody body ? body.Refused(unreadable) : new RefusedException(unreadable);

    private RefusedException Refused(AdminError refusal)
    {
        Refusal = refusal;
        return new RefusedException(refusal);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Read the body asynchronously.");

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // The body underneath is the server's.
        if (disposing)
        {
            _deadline?.Dispose();
        }

        base.Dispose(disposing);
    }
}
