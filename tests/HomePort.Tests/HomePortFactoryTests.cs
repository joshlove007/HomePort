using System.Runtime.CompilerServices;
using HomePort.Tests.Oidc;
using HomePort.Web.Auth.Oidc;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class HomePortFactoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_finished_host_leaves_memory(bool callsOut)
    {
        // Every test starts one or more, and thousands of them don't fit.
        var services = callsOut ? await CallOutAsync() : await RunOneAsync();

        for (var i = 0; i < 100 && services.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }

        Assert.False(services.IsAlive, "Something still holds the host after it was disposed (HomePortFactory).");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunOneAsync()
    {
        using var factory = new HomePortFactory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(new Uri("/signin", UriKind.Relative), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return new WeakReference(factory.Services);
    }

    // A connection HomePort opened to one of the test's stand-ins leads back to the test.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> CallOutAsync()
    {
        using var test = new OidcTestApp();
        await using var scope = test.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OidcHttp>().GetDiscoveryAsync(FakeIdp.DiscoveryUrl, fresh: true, TestContext.Current.CancellationToken);
        return new WeakReference(test.App.Services);
    }
}
