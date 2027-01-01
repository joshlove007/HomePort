using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Console;

namespace HomePort.Web.Hosting;

/// <summary>Bootstrap options, reverse-proxy trust, Data Protection keys and security headers.</summary>
internal static class HostingSetup
{
    /// <summary>Data Protection's application name: payloads only open under the same name (a restore relies on it).</summary>
    public const string DataProtectionApplicationName = "HomePort";

    /// <summary>Reads <see cref="HomePortOptions"/>, registers it as a singleton and returns it for the other setup calls.</summary>
    public static HomePortOptions AddHomePortHosting(this WebApplicationBuilder builder)
    {
        var options = HomePortOptions.Load(builder.Configuration, builder.Environment.ContentRootPath);
        Directory.CreateDirectory(options.ResolvedDataPath);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(HostCommands.Current);
        builder.Services.AddSingleton<IHttpContextFactory, UnreadableHosts>();

        // When nobody reads standard output, .NET's console log would make whoever logs wait once its queue is full: every
        // request that logs something, and a stop. Lines that don't fit are dropped instead, and it says how many.
        builder.Services.Configure<ConsoleLoggerOptions>(console => console.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite);

        builder.Services.Configure<ForwardedHeadersOptions>(forwarded =>
        {
            // Behind a TLS-terminating reverse proxy the app has to trust X-Forwarded-Proto so redirects and cookies
            // use https, but only from the proxy's network. Not X-Forwarded-Host: proxies often pass on whatever the
            // client sent there, so Request.Host stays the Host header the proxy routed by. Forward auth reads the
            // header itself (TrustedProxy.ForwardedHost), only for the protected app's sign-in link. The networks come
            // from TrustedProxy.UseTrustedProxies, since they can change while HomePort runs.
            forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        });

        builder.Services.AddDataProtection()
            .SetApplicationName(DataProtectionApplicationName)
            .PersistKeysToFileSystem(PrivateDirectory.Ensure(Path.Combine(options.ResolvedDataPath, "keys")));

        builder.Services.AddHealthChecks();

        // Browsers signed in to several apps on one parent domain send big Cookie headers (session chunks, other apps'
        // sessions), and the built-in gate passes them through. Match nginx's large_client_header_buffers 8 × 32k, which
        // DSM's reverse proxy uses: a 32 KB request line, 64 KB of headers in all (Kestrel's defaults are 8 KB and 32 KB).
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            // No "Server: Kestrel": it helps nobody, and a gated app's answer carries the app's own or none.
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestLineSize = 32 * 1024;
            kestrel.Limits.MaxRequestHeadersTotalSize = 64 * 1024;
        });

        return options;
    }

    /// <summary>The first middleware: forwarded headers, error pages and security headers.</summary>
    public static void UseHomePortHosting(this WebApplication app, HomePortOptions options)
    {
        app.UseTrustedProxyMarker(options);
        app.UseUntrustedProxyWarning(options);
        app.UseTrustedProxies();
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
            app.UseWhen(Https.EdgeRequests.MaySendHsts, own => own.UseHsts());
        }

        app.UseHomePortSecurityHeaders(options);

        app.UseStatusCodePagesWithReExecute("/status/{0}", createScopeForStatusCodePages: true);
        // People get a status page; API callers get bare status codes (or their own JSON). Not done with UseWhen,
        // because a branch loses the routing that re-execution needs.
        app.Use((context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api") && context.Features.Get<IStatusCodePagesFeature>() is { } statusPages)
            {
                statusPages.Enabled = false;
            }

            return next(context);
        });
    }
}
