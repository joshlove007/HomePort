namespace HomePort.Web.Tabs;

/// <summary>Services for tabs: the tab editor's "can it be shown inside HomePort" check and the portal's "is it answering".</summary>
internal static class TabsSetup
{
    public static void AddHomePortTabs(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<FrameCheckGate>();
        builder.Services.AddSingleton(FrameCheckSettings.Default);
        builder.Services.AddSingleton<FrameCheck>();
        builder.Services.AddSingleton<TabReachability>();
    }
}
