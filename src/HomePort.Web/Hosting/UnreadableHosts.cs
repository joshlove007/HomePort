using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace HomePort.Web.Hosting;

/// <summary>
/// Answers 400 to a request whose host name can't be read, such as <c>xn--a.example.com</c>, or that has two. ASP.NET Core reads the name for its
/// own log before the first middleware runs, and throws there, so no middleware can answer. The name is therefore looked at
/// one step earlier, and an unreadable one is taken off the request.
/// </summary>
internal sealed class UnreadableHosts(IServiceProvider services) : IHttpContextFactory
{
    private readonly DefaultHttpContextFactory _inner = new(services);

    /// <summary>On a request whose host was unreadable.</summary>
    private sealed class Marker
    {
        public static readonly Marker Instance = new();
    }

    public HttpContext Create(IFeatureCollection featureCollection)
    {
        if (featureCollection.Get<IHttpRequestFeature>()?.Headers is { } headers && !IsReadable(headers.Host))
        {
            headers.Host = string.Empty;
            featureCollection.Set(Marker.Instance);
        }

        return _inner.Create(featureCollection);
    }

    public void Dispose(HttpContext httpContext) => _inner.Dispose(httpContext);

    /// <summary>Has to be the first middleware: nothing else may take the request for one without a host.</summary>
    public static void Use(WebApplication app) => app.Use((http, next) =>
    {
        if (http.Features.Get<Marker>() is null)
        {
            return next(http);
        }

        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        return Task.CompletedTask;
    });

    // Reads it the way Request.Host does, so whatever that can't read is found here.
    private static bool IsReadable(StringValues host)
    {
        try
        {
            var read = HostString.FromUriComponent(host.ToString());
            _ = (read.Host, read.Port);
            return host.Count <= 1;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
