using HomePort.Integrations;
using HomePort.Web.Hosting;
using Microsoft.Extensions.Http;

namespace HomePort.Web.Homepage;

/// <summary>The homepage: widget discovery, each widget's own services, and the shared integration HTTP plumbing.</summary>
internal static class HomepageSetup
{
    public static void AddHomepage(this WebApplicationBuilder builder, HomePortOptions options)
    {
        var widgets = HomepageWidgets.Discover();
        builder.Services.AddSingleton(widgets);
        builder.Services.AddSingleton<WidgetHealth>();
        builder.Services.AddSingleton<WidgetPrints>();
        builder.Services.AddTransient(services => new ConnectionTest(services.GetRequiredService<IServiceScopeFactory>(), services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()));
        builder.Services.AddHttpContextAccessor();
        builder.Services.ConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(handlers =>
            handlers.AdditionalHandlers.Add(new UpstreamReads.Mark(handlers.Services.GetRequiredService<IHttpContextAccessor>()))));
        builder.Services.AddIntegrationHttp();
        builder.Services.Configure<HomepageImageOptions>(builder.Configuration.GetSection(HomePortOptions.SectionName));
        builder.Services.Configure<IntegrationHttpOptions>(http => http.CustomCaPath = CustomCaPath(options));
        foreach (var widget in widgets.All)
        {
            widget.Create().AddServices(builder);
        }

        // Organizr's Misc homepage settings: the YouTube search route, which belongs to no card.
        builder.Services.AddIntegrationClient(Widgets.Misc.YouTubeCompat.ClientName);
        builder.Services.AddSingleton<Widgets.Misc.YouTubeSearchCache>();
        builder.Services.AddSingleton<Widgets.Misc.YouTubeQuota>();
    }

    /// <summary>Where the uploaded CA lives: <c>&lt;DataPath&gt;/certs/custom-ca.pem</c>. Public certificates only, never keys.</summary>
    public static string CustomCaPath(HomePortOptions options) => Path.Combine(options.ResolvedDataPath, "certs", "custom-ca.pem");
}
