using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.AdminApi;
using Microsoft.AspNetCore.Mvc;

namespace HomePort.Web.Tabs;

/// <summary>Reads and changes how HomePort is used after setup; changing it is an Admin-only, High-risk operation.</summary>
internal static class PortalModeApiEndpoints
{
    internal sealed record ModeView(string Mode);
    internal sealed class ModeBody
    {
        public string? Mode { get; set; }
    }

    public static void MapPortalModeAdminApi(this RouteGroupBuilder api)
    {
        var portal = api.MapGroup("/portal").WithTags("Portal");
        portal.MapGet("/mode", GetAsync)
            .RequireAdminApi(AgentScopes.Read)
            .WithName("portal.mode.get")
            .WithSummary("Read how HomePort is used: full or front-door")
            .Produces<ModeView>();
        portal.MapPut("/mode", PutAsync)
            .RequireAdminApi(AgentScopes.ConfigApply, GroupLevels.Admin, AdminRisk.High)
            .WithIdempotency()
            .WithName("portal.mode.update")
            .WithSummary("Change how HomePort is used; takes If-Match and an Admin token with admin:high")
            .Accepts<ModeBody>("application/json")
            .Produces<ModeView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesValidationProblem(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> GetAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var view = await ReadAsync(call, cancellationToken);
        return ETags.With(TypedResults.Ok(view), ETags.For(view));
    }

    private static async Task<IResult> PutAsync(
        AdminCall call, HttpRequest request, [FromHeader(Name = "If-Match")] string? ifMatch, CancellationToken cancellationToken)
    {
        var (body, _, problem) = await ApiBody.ReadAsync<ModeBody>(request, cancellationToken);
        if (body is null)
        {
            return problem!;
        }
        var mode = PortalMode.Parse(body.Mode);
        if (mode is null)
        {
            return ApiBody.Invalid("Mode is full or front-door.", new Dictionary<string, string[]> { ["mode"] = ["Use full or front-door."] });
        }
        if (call.MayChange(ItemOwner.HomePort) is { } owner)
        {
            return owner.ToProblem();
        }

        ModeView view = null!;
        var error = await AdminWrite.RunAsync(call.Db, async () =>
        {
            view = await ReadAsync(call, cancellationToken);
            if (ETags.Mismatch(ETags.For(view), ifMatch) is { } mismatch)
            {
                return mismatch;
            }
            if (view.Mode != mode)
            {
                AdminAudit.Add(call, "config.update", PortalMode.AuditText(view.Mode, mode));
                await PortalMode.SaveAsync(call.Services.GetRequiredService<SettingsStore>(), mode, cancellationToken);
                view = new ModeView(mode);
            }
            return null;
        }, cancellationToken);
        return error is not null ? error.ToProblem() : ETags.With(TypedResults.Ok(view), ETags.For(view));
    }

    private static async Task<ModeView> ReadAsync(AdminCall call, CancellationToken cancellationToken)
    {
        var settings = await call.Services.GetRequiredService<SettingsStore>().GetAsync<PortalSettings>(PortalSettings.Section, cancellationToken);
        return new ModeView(PortalMode.Parse(settings.Mode) ?? PortalMode.Full);
    }
}
