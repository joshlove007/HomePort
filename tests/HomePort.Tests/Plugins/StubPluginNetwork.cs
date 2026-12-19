using System.Collections.Concurrent;
using HomePort.Web.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Plugins;

/// <summary>
/// Stands in for the network the HealthChecks and ShuckStop plugins reach: records every request and answers with
/// <see cref="Respond"/>. Nothing leaves the test.
/// </summary>
public sealed class StubPluginNetwork : IDisposable
{
    public StubPluginNetwork() =>
        Factory = new HomePortFactory { TestServices = services => services.AddSingleton(new PluginNetwork(() => new Handler(this))) };

    public HomePortFactory Factory { get; }

    public ConcurrentQueue<Uri> Requests { get; } = new();

    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK);

    public void Dispose() => Factory.Dispose();

    private sealed class Handler(StubPluginNetwork owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner.Requests.Enqueue(request.RequestUri!);
            return Task.FromResult(owner.Respond(request));
        }
    }
}
