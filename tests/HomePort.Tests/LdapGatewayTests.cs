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

    // Active Directory keeps objectGUID with its first three fields little-endian, as .NET's Guid(byte[]) reads them.
    [Theory]
    [InlineData("67452301ab89efcd0123456789abcdef", null, "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData(null, " 9f3c1e2a-4b5d-4c6e-8f70-112233445566 ", "9f3c1e2a-4b5d-4c6e-8f70-112233445566")]
    [InlineData("67452301ab89efcd0123456789abcdef", "9f3c1e2a-4b5d-4c6e-8f70-112233445566", "01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("00000000000000000000000000000000", null, null)]
    [InlineData("67452301ab89efcd", null, null)]
    [InlineData(null, "not-a-uuid", null)]
    [InlineData(null, "00000000-0000-0000-0000-000000000000", null)]
    [InlineData(null, null, null)]
    public void The_directory_object_id_comes_from_objectGUID_or_entryUUID(string? objectGuidHex, string? entryUuid, string? expected) =>
        Assert.Equal(expected is null ? null : Guid.Parse(expected), LdapGateway.ObjectId(objectGuidHex is null ? null : Convert.FromHexString(objectGuidHex), entryUuid));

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
