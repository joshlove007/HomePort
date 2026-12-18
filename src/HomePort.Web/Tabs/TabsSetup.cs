namespace HomePort.Web.Tabs;

/// <summary>Services for tabs: the client behind the tab editor's "can it be shown inside HomePort" check.</summary>
internal static class TabsSetup
{
    public static void AddHomePortTabs(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<FrameCheckGate>();
        builder.Services.AddHttpClient<FrameCheck>(client =>
            {
                client.Timeout = FrameCheck.Timeout;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("HomePort");
            })
            .ConfigurePrimaryHttpMessageHandler(FrameCheck.CreateHandler);
    }
}
