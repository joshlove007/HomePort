using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Hosting;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Plans;

/// <summary>
/// <c>/api/admin/v1/plans</c> (docs/admin-api.md "Plans"): make a plan, read its status, cancel it. All with
/// <c>config:plan</c>; a token sees and cancels only its own plans (Rigging's tokens, each other's: <see cref="PlansAdmin.SameMakerAsync"/>). Nothing here approves or applies: that's an Admin on
/// <c>/admin/plans/{id}</c>, never a token.
/// </summary>
internal static class PlansApiEndpoints
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 32,
    };

    internal sealed record PlanStepView(int Number, string Op, int? Id, string? Category, JsonElement? Body, string Precondition, string Risk, IReadOnlyList<string> Reasons)
    {
        /// <summary>For <c>address.update</c>: what HomePort warned about when the plan was made.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Warnings { get; init; }
    }

    /// <summary>The token that made a plan.</summary>
    internal sealed record PlanTokenView(int Id, string Name);

    /// <summary>A plan as its maker reads it. <see cref="Hash"/> is HomePort's, of the stored steps; an approval is for exactly these.</summary>
    /// <param name="CreatedByToken">Null when a person made it without a token.</param>
    internal sealed record PlanView(
        string Id, string? ClientRef, PlanTokenView? CreatedByToken, string Status, string Risk, bool PlanOnly, string Hash, DateTime Created, DateTime Expires, DateTime? Approved, DateTime? Applied,
        string? Reason, string ApprovalUrl, string? Text, IReadOnlyList<PlanStepView> Steps);

    internal sealed record PlanList(IReadOnlyList<PlanView> Items);

    public static void MapPlansAdminApi(this RouteGroupBuilder api)
    {
        var plans = api.MapGroup("/plans").WithTags("Plans");

        plans.MapPost("/", CreateAsync)
            .RequireAdminApi(AgentScopes.ConfigPlan, GroupLevels.Admin)
            .WithIdempotency()
            .WithName("plans.create")
            .WithSummary("Make a plan: steps that use the tab, category, gate and address writes. Nothing changes until an Admin approves it")
            .Accepts<PlanRequest>("application/json")
            .Produces<PlanView>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        plans.MapGet("/", ListAsync)
            .RequireAdminApi(AgentScopes.ConfigPlan, GroupLevels.Admin)
            .WithName("plans.list")
            .WithSummary("The plans you made, newest first (a session sees everyone's); ?clientRef= finds yours with that clientRef, however old (Rigging's tokens share theirs)")
            .Produces<PlanList>();

        plans.MapGet("/{id}", GetAsync)
            .RequireAdminApi(AgentScopes.ConfigPlan, GroupLevels.Admin)
            .WithName("plans.get")
            .WithSummary("One plan and its status: pending, applied, stale, rejected, cancelled or expired")
            .Produces<PlanView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        plans.MapPost("/{id}/cancel", CancelAsync)
            .RequireAdminApi(AgentScopes.ConfigPlan, GroupLevels.Admin)
            .WithName("plans.cancel")
            .WithSummary("Withdraw a pending plan you made")
            .Produces<PlanView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> CreateAsync(AdminCall call, HttpRequest request, CancellationToken cancellationToken)
    {
        if (await GateApiEndpoints.ReadTextAsync(request, GateApiEndpoints.MaxBodyLength, cancellationToken) is not { } text)
        {
            return AdminProblem.Result(StatusCodes.Status413PayloadTooLarge, "request.too-large", "The body is larger than 64,000 characters.");
        }

        PlanRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<PlanRequest>(text, Json);
        }
        catch (JsonException e)
        {
            return ApiBody.Invalid(e.Path is { Length: > 1 } path
                ? $"The body can't be read at {path}: an unknown field (a plan takes note and steps; HomePort works out its hash), a typo, or a value of the wrong kind."
                : "That isn't JSON. Check the brackets, quotes and commas.");
        }

        if (body is null)
        {
            return ApiBody.Invalid("Send { \"steps\": [...] }.");
        }

        var (plan, error, step) = await PlansAdmin.CreateAsync(call, body, cancellationToken);
        if (error is not null)
        {
            if (error.Data is PlansAdmin.ClientRefTaken taken)
            {
                return AdminProblem.Result(error.Status, error.Code!, error.Message, extra: new Dictionary<string, object?> { ["planId"] = taken.PlanId });
            }

            if (step is not { } number)
            {
                return error.ToProblem();
            }

            var (status, code, title) = error.Code == "plan.stale"
                ? (StatusCodes.Status412PreconditionFailed, "precondition-failed", "it changed since you read it. Read it again and send its new ETag in ifMatch.")
                : (error.Status, error.Code ?? AdminProblem.CodeFor(error.Status), error.Message);
            return AdminProblem.Result(status, code, $"Step {number.ToString(CultureInfo.InvariantCulture)}: {title}", extra: new Dictionary<string, object?> { ["step"] = number });
        }

        var view = (await ViewsAsync([plan!], call, cancellationToken))[0];
        return TypedResults.Created($"{AdminApiEndpoints.BasePath}/plans/{view.Id}", view);
    }

    private static async Task<IResult> ListAsync(AdminCall call, string? clientRef, CancellationToken cancellationToken)
    {
        var wanted = clientRef?.Trim();
        var plans = await (await PlansAdmin.VisibleAsync(call, cancellationToken))
            .Where(p => wanted == null || p.ClientRef == wanted)
            .OrderByDescending(p => p.Created).Take(50).ToListAsync(cancellationToken);
        return TypedResults.Ok(new PlanList(await ViewsAsync(plans, call, cancellationToken)));
    }

    private static async Task<IResult> GetAsync(AdminCall call, string id, CancellationToken cancellationToken) =>
        await (await PlansAdmin.VisibleAsync(call, cancellationToken)).FirstOrDefaultAsync(p => p.Id == id, cancellationToken) is { } plan
            ? TypedResults.Ok((await ViewsAsync([plan], call, cancellationToken))[0])
            : NotFound();

    private static async Task<IResult> CancelAsync(AdminCall call, string id, CancellationToken cancellationToken)
    {
        if (await PlansAdmin.CancelAsync(call, id, cancellationToken) is { } error)
        {
            return error.ToProblem();
        }

        return TypedResults.Ok((await ViewsAsync([(await PlansAdmin.FindAsync(call.Db, id, cancellationToken))!], call, cancellationToken))[0]);
    }

    private static async Task<List<PlanView>> ViewsAsync(IReadOnlyList<AgentPlan> plans, AdminCall call, CancellationToken cancellationToken)
    {
        var tokenIds = plans.Select(p => p.CreatedByTokenId).OfType<int>().Distinct().ToList();
        var names = await call.Db.ApiTokens.AsNoTracking().Where(t => tokenIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, cancellationToken);
        return [.. plans.Select(plan => View(plan, call, plan.CreatedByTokenId is { } id && names.TryGetValue(id, out var name) ? new PlanTokenView(id, name) : null))];
    }

    private static PlanView View(AgentPlan plan, AdminCall call, PlanTokenView? createdByToken)
    {
        var steps = PlanDocument.Parse(plan.Operations)?.Steps ?? [];
        var publicUrl = call.Services.GetRequiredService<HomePortOptions>().PublicUrl?.TrimEnd('/') ?? string.Empty;
        return new PlanView(
            plan.Id, plan.ClientRef, createdByToken, PlansAdmin.StatusOf(plan, call.Now), plan.Risk, plan.PlanOnly, "sha256:" + plan.Hash, plan.Created, plan.Expires, plan.Approved,
            plan.Applied, plan.Reason, $"{publicUrl}{PlansAdmin.ApprovalPath}/{plan.Id}", plan.Text,
            [.. steps.Select((s, i) => new PlanStepView(i + 1, s.Op, s.Id, s.Category, s.Body, s.Precondition, s.Risk, s.Reasons) { Warnings = s.Warnings })]);
    }

    private static IResult NotFound() => AdminProblem.Result(StatusCodes.Status404NotFound, "plan.not-found", "There's no such plan, or it isn't yours.");
}
