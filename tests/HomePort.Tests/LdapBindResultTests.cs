using System.Net;
using System.Net.Sockets;
using HomePort.Web.Auth;

namespace HomePort.Tests;

public class LdapBindResultTests
{
    [Theory]
    [InlineData(19, "Failed", true)]
    [InlineData(53, "Failed", true)]
    [InlineData(8, "Failed", true)]
    [InlineData(51, "Failed", false)]
    [InlineData(52, "Failed", false)]
    [InlineData(49, "InvalidCredentials", false)]
    public async Task The_directorys_result_code_says_whether_it_refused_the_password(int code, string status, bool refused)
    {
        var cancel = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = AnswerBindAsync(listener, (byte)code, cancel);
        var settings = new LdapSettings { Enabled = true, Hosts = [$"ldap://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"] };

        var result = await new LdapGateway().BindAsync(settings, "someone", "password", null, cancel);
        await serving;

        // invalidCredentials counts as a refusal by its status (LdapDirectory).
        Assert.Equal((status, refused), (result.Status.ToString(), result.Refused));
    }

    // Answers one bind request with the result code, echoing its message id.
    private static async Task AnswerBindAsync(TcpListener listener, byte code, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        var stream = client.GetStream();
        var request = new byte[512];
        var read = await stream.ReadAsync(request, cancellationToken);
        Assert.True(read > 0);
        var at = 2 + ((request[1] & 0x80) != 0 ? request[1] & 0x7F : 0);
        var id = request[at..(at + 2 + request[at + 1])];
        byte[] operation = [0x61, 0x07, 0x0A, 0x01, code, 0x04, 0x00, 0x04, 0x00];
        byte[] response = [0x30, (byte)(id.Length + operation.Length), .. id, .. operation];
        await stream.WriteAsync(response, cancellationToken);
        // Until the client hangs up.
        while (await stream.ReadAsync(request, cancellationToken) > 0)
        {
        }
    }
}
