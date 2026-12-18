using HomePort.Web.Auth;

namespace HomePort.Tests;

public sealed class LdapGatewayTests
{
    [Fact]
    public async Task Cancelling_stops_the_wait_while_the_bind_finishes_on_its_own()
    {
        using var gateway = new BlockingGateway();
        using var cancel = new CancellationTokenSource();

        var bind = gateway.BindAsync(new LdapSettings { Enabled = true, Hosts = ["ldap://dc.corp.test"] }, "someone", "password", null, cancel.Token);
        await gateway.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bind);
        Assert.True(gateway.WorkerToken.IsCancellationRequested);
        Assert.False(gateway.Finished.Task.IsCompleted);

        gateway.Release.Set();
        await gateway.Finished.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A bind that blocks its worker until <see cref="Release"/> is set, like a directory that doesn't answer.</summary>
    private sealed class BlockingGateway : LdapGateway, IDisposable
    {
        public ManualResetEventSlim Release { get; } = new();

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken WorkerToken { get; private set; }

        internal override LdapBindResult Bind(LdapSettings settings, string name, string password, LdapLookup? lookup, CancellationToken cancellationToken)
        {
            WorkerToken = cancellationToken;
            Started.SetResult();
            // Like the library's own calls, it doesn't notice the cancellation.
            Release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            Finished.SetResult();
            return new LdapBindResult(LdapBindStatus.Ok);
        }

        public void Dispose() => Release.Dispose();
    }
}
