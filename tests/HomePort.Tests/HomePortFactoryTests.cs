using System.Runtime.CompilerServices;

namespace HomePort.Tests;

public sealed class HomePortFactoryTests
{
    [Fact]
    public async Task A_finished_host_leaves_memory()
    {
        // Every test starts one or more, and thousands of them don't fit.
        var services = await RunOneAsync();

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
}
