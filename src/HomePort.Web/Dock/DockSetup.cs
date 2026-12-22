namespace HomePort.Web.Dock;

/// <summary>Services for docking apps (docs/dock/protocol.md): the fetches, and pairings in progress.</summary>
internal static class DockSetup
{
    public static void AddHomePortDock(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(DockFetchSettings.Default);
        builder.Services.AddSingleton<DockFetch>();
        builder.Services.AddSingleton<DockPairing>();
    }
}
