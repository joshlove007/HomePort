using HomePort.Data;

namespace HomePort.Web.AdminApi;

/// <summary>
/// One family in <c>GET /gate/capabilities</c> (docs/admin-api.md, "What this HomePort can do"). Each area registers its own as a
/// singleton, with only what this version really has.
/// </summary>
/// <param name="Read">What it can do here and now, or null to leave the family out.</param>
internal sealed record CapabilityFamily(string Name, Func<IServiceProvider, object?> Read);

internal static class Capabilities
{
    internal sealed record CapabilityList(IReadOnlyDictionary<string, object> Families);

    public static void MapCapabilities(this RouteGroupBuilder api) =>
        api.MapGet("/gate/capabilities", (IServiceProvider services) => TypedResults.Ok(new CapabilityList(
                services.GetServices<CapabilityFamily>()
                    .Select(family => (family.Name, Can: family.Read(services)))
                    .Where(family => family.Can is not null)
                    .ToDictionary(family => family.Name, family => family.Can!, StringComparer.Ordinal))))
            .RequireAdminApi(AgentScopes.GateRead, GroupLevels.Admin, or: [AgentScopes.CertificatesRead, AgentScopes.CertificatesWrite])
            .WithTags("Gate")
            .WithName("gate.capabilities")
            .WithSummary("What this HomePort can do, for tools that work with several versions")
            .Produces<CapabilityList>();
}
