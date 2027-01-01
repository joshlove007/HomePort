namespace HomePort.Web.Dock;

/// <summary>Services for docking apps (the Dock spec): the fetches, and pairings in progress.</summary>
internal static class DockSetup
{
    public static void AddHomePortDock(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(DockFetchSettings.Default);
        builder.Services.AddSingleton<DockFetch>();
        builder.Services.AddSingleton<DockPairing>();
        builder.Services.AddSingleton<DockKnown>();
        builder.Services.AddSingleton<DockGateProof>();
        builder.Services.AddSingleton<ShipManifests>();
        builder.Services.AddSingleton<ShipRefresh>();
    }
}
