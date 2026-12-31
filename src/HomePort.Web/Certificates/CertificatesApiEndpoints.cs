using System.Text;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using Microsoft.AspNetCore.Mvc;

namespace HomePort.Web.Certificates;

/// <summary>
/// <c>/api/admin/v1/certificates</c> (contract C26; docs/admin-api.md, "Certificates"): a tool such as Rigging gets certificates for
/// HomePort without ever seeing a private key. No answer has a key in it, so none can end up in a log or a stored answer.
/// </summary>
internal static class CertificatesApiEndpoints
{
    /// <summary>The largest chain, in bytes.</summary>
    private const int MaxChain = 64 * 1024;

    // As JSON the line breaks take two characters each. Anything longer than this is over MaxChain whatever it is.
    private const int MaxChainBody = 2 * MaxChain;

    internal sealed record RequestBody(string? Id, List<string?>? Names, bool NewKey = false);

    internal sealed record RequestView(string RequestId, string Id, IReadOnlyList<string> Names, string Csr, DateTime Expires);

    internal sealed record ChainBody(string? Chain);

    internal sealed record VersionView(IReadOnlyList<string> Names, string Issuer, DateTime NotBefore, DateTime NotAfter, string Fingerprint);

    internal sealed record PendingView(string RequestId, IReadOnlyList<string> Names, DateTime Created, DateTime Expires);

    /// <param name="Names">With the fields up to the fingerprint, null for an id that never had a certificate.</param>
    /// <param name="InUse">HomePort answers on HTTPS now and at least one address uses it.</param>
    internal sealed record CertificateView(
        string Id, string Owner, IReadOnlyList<string>? Names, string? Issuer, DateTime? NotBefore, DateTime? NotAfter, string? Fingerprint,
        string State, bool InUse, IReadOnlyList<string> UsedFor, VersionView? Previous, PendingView? Pending, CertificateRefusal? LastRefusal);

    internal sealed record CertificateList(IReadOnlyList<CertificateView> Certificates);

    internal sealed record ChainApplied(bool Applied, bool Routine, CertificateView Certificate);

    public static void MapCertificatesAdminApi(RouteGroupBuilder api)
    {
        var certificates = api.MapGroup("/certificates").WithTags("Certificates");

        certificates.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.CertificatesRead, GroupLevels.Admin)
            .WithName("certificates.list")
            .WithSummary("Every certificate HomePort has, never a private key")
            .Produces<CertificateList>();

        certificates.MapGet("/{id}", GetAsync)
            .RequireAdminApi(AgentScopes.CertificatesRead, GroupLevels.Admin)
            .WithName("certificates.get")
            .WithSummary("One certificate, with its ETag")
            .Produces<CertificateView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        certificates.MapPost("/requests", AskAsync)
            .RequireAdminApi(AgentScopes.CertificatesWrite, GroupLevels.Admin)
            .WithIdempotency()
            .WithName("certificates.request")
            .WithSummary("Make a key in HomePort and get its signing request, or get the one that's waiting (Rigging)")
            .Accepts<RequestBody>("application/json")
            .Produces<RequestView>(StatusCodes.Status201Created)
            .Produces<RequestView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        certificates.MapPut("/requests/{requestId}/chain", SendChainAsync)
            .RequireAdminApi(AgentScopes.CertificatesWrite, GroupLevels.Admin)
            .WithName("certificates.send-chain")
            .WithSummary("Send the signed certificate for a request, with its chain (Rigging)")
            .Accepts<ChainBody>("application/json")
            .Produces<ChainApplied>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        certificates.MapDelete("/{id}/previous", DeletePreviousAsync)
            .RequireAdminApi(AgentScopes.CertificatesWrite, GroupLevels.Admin)
            .WithName("certificates.delete-previous")
            .WithSummary("Destroy the key of the certificate before this one. Needs If-Match (Rigging)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);

        certificates.MapDelete("/{id}", DeleteAllAsync)
            .RequireAdminApi(AgentScopes.CertificatesWrite, GroupLevels.Admin)
            .WithName("certificates.delete")
            .WithSummary("Destroy a certificate and all its keys. Needs If-Match (Rigging)")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
    }

    private static async Task<IResult> ListAsync(AdminCall call, CancellationToken cancellationToken) =>
        TypedResults.Ok(new CertificateList([.. (await CertificateOverview.ReadAsync(call.Services, cancellationToken)).Certificates.Select(row => View(call, row))]));

    private static async Task<IResult> GetAsync(AdminCall call, string id, CancellationToken cancellationToken) =>
        (await CertificateOverview.ReadAsync(call.Services, cancellationToken)).Certificates.FirstOrDefault(row => row.Item.Id == id) is { } row
            ? ETags.With(TypedResults.Ok(View(call, row)), CertificatesAdmin.ETagOf(row.Item, row.HasPendingKey))
            : CertificatesAdmin.NoSuch.ToProblem();

    private static async Task<IResult> AskAsync(AdminCall call, HttpRequest http, CertificateHousekeeping housekeeping, CancellationToken cancellationToken)
    {
        var (body, _, problem) = await ApiBody.ReadAsync<RequestBody>(http, cancellationToken);
        if (body is null)
        {
            return problem!;
        }

        CertificateRequested? request = null;
        var isNew = false;
        var error = await AdminWrite.RunAsync(call, async () =>
        {
            (request, isNew, var refused) = await CertificatesAdmin.AskAsync(call, body.Id, body.Names, body.NewKey, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            return error.ToProblem();
        }

        if (isNew)
        {
            await housekeeping.RunAsync(CancellationToken.None);
        }

        var view = new RequestView(request!.Id, body.Id!, request.Names, request.Csr, request.Expires);
        return isNew ? TypedResults.Json(view, statusCode: StatusCodes.Status201Created) : TypedResults.Ok(view);
    }

    private static async Task<IResult> SendChainAsync(
        AdminCall call, string requestId, HttpRequest http, CertificateHousekeeping housekeeping, CancellationToken cancellationToken)
    {
        var (body, _, problem) = await ApiBody.ReadAsync<ChainBody>(http, cancellationToken, MaxChainBody);
        if (body is null)
        {
            return problem!;
        }

        var chain = body.Chain ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(chain) > MaxChain)
        {
            return AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The chain is larger than 64 KiB.");
        }

        CertificateStatus? applied = null;
        var error = await AdminWrite.RunAsync(call, async () =>
        {
            (applied, var refused) = await CertificatesAdmin.SendChainAsync(call, requestId, chain, cancellationToken);
            return refused;
        }, cancellationToken);
        if (error is not null)
        {
            if (error.Status == StatusCodes.Status422UnprocessableEntity)
            {
                await AdminWrite.RunAsync(call, () => CertificatesAdmin.NoteRefusalAsync(call, requestId, error, cancellationToken), cancellationToken);
            }

            return error.ToProblem();
        }

        await housekeeping.RunAsync(CancellationToken.None);
        var version = applied!.Item.Current?.RequestId == requestId ? applied.Item.Current : applied.Item.Previous;
        return ETags.With(TypedResults.Ok(new ChainApplied(true, version!.Routine, View(call, applied))), CertificatesAdmin.ETagOf(applied.Item, applied.HasPendingKey));
    }

    private static Task<IResult> DeletePreviousAsync(
        AdminCall call, string id, [FromHeader(Name = "If-Match")] string? ifMatch, CertificateHousekeeping housekeeping, CancellationToken cancellationToken) =>
        DeleteAsync(call, id, onlyPrevious: true, ifMatch, housekeeping, cancellationToken);

    private static Task<IResult> DeleteAllAsync(
        AdminCall call, string id, [FromHeader(Name = "If-Match")] string? ifMatch, CertificateHousekeeping housekeeping, CancellationToken cancellationToken) =>
        DeleteAsync(call, id, onlyPrevious: false, ifMatch, housekeeping, cancellationToken);

    private static async Task<IResult> DeleteAsync(
        AdminCall call, string id, bool onlyPrevious, string? ifMatch, CertificateHousekeeping housekeeping, CancellationToken cancellationToken)
    {
        if (await AdminWrite.RunAsync(call, () => CertificatesAdmin.DeleteAsync(call, id, onlyPrevious, ifMatch, cancellationToken), cancellationToken) is { } error)
        {
            return error.ToProblem();
        }

        // This is what deletes the key's files, now that the change is saved.
        await housekeeping.RunAsync(CancellationToken.None);
        return TypedResults.NoContent();
    }

    // The database's words for the current certificate, also when its key isn't here any more: state says so.
    private static CertificateView View(AdminCall call, CertificateStatus row)
    {
        var (item, current, previous) = (row.Item, row.Item.Current, row.Item.Previous);
        return new CertificateView(
            item.Id, item.Owner, current?.Names, current?.Issuer, current?.NotBefore, current?.NotAfter, current?.Fingerprint,
            row.State, InUse: call.Services.GetRequiredService<Https.EdgeListeners>().Status.Https && row.UsedFor.Count > 0, row.UsedFor,
            previous is null ? null : new VersionView(previous.Names, previous.Issuer, previous.NotBefore, previous.NotAfter, previous.Fingerprint),
            row.HasPendingKey ? new PendingView(item.Pending!.Id, item.Pending.Names, item.Pending.Created, item.Pending.Expires) : null,
            row.HasPendingKey ? item.LastRefusal : null);
    }
}
