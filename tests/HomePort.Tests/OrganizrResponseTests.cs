using System.Text.Json;
using HomePort.Web.Compat;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class OrganizrResponseTests
{
    [Fact]
    public async Task Success_has_the_envelope_with_explicit_nulls()
    {
        var (status, contentType, body) = await ExecuteAsync(OrganizrResponse.Success());

        Assert.Equal(200, status);
        Assert.Equal("application/json;charset=UTF-8", contentType);
        Assert.Equal("""{"response":{"result":"success","message":null,"data":null}}""", body);
    }

    [Fact]
    public async Task Data_keeps_the_names_it_was_given()
    {
        var (_, _, body) = await ExecuteAsync(OrganizrResponse.Success(new { category_id = 0, groupID = 4 }, "Tab added"));

        Assert.Equal("""{"response":{"result":"success","message":"Tab added","data":{"category_id":0,"groupID":4}}}""", body);
    }

    [Fact]
    public async Task Not_authorized_is_a_401_error_and_never_has_exceptions()
    {
        var (status, _, body) = await ExecuteAsync(OrganizrResponse.NotAuthorized());

        Assert.Equal(401, status);
        using var json = JsonDocument.Parse(body);
        var response = json.RootElement.GetProperty("response");
        Assert.Equal("error", response.GetProperty("result").GetString());
        Assert.Equal("Not Authorized", response.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, response.GetProperty("data").ValueKind);
        Assert.False(response.TryGetProperty("exceptions", out _));
        Assert.Equal(["result", "message", "data"], response.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Unknown_endpoint_and_warning_shapes()
    {
        var (status, _, body) = await ExecuteAsync(OrganizrResponse.EndpointNotFound("/api/v2/nope", "GET"));
        Assert.Equal(404, status);
        Assert.Equal("""{"response":{"result":"error","message":"Endpoint Not Found or Defined","data":{"endpoint":"/api/v2/nope","method":"GET"}}}""", body);

        (_, _, body) = await ExecuteAsync(OrganizrResponse.Warning("2FA-incorrect"));
        Assert.Contains("\"result\":\"warning\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_204_has_no_body()
    {
        var (status, _, body) = await ExecuteAsync(OrganizrResponse.Success(message: "Tab deleted", statusCode: 204));

        Assert.Equal(204, status);
        Assert.Empty(body);
    }

    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(1, 1, true)]
    [InlineData(4, 1, false)]
    [InlineData(999, 998, false)]
    [InlineData(999, 999, true)]
    public async Task Compat_level_check_answers_with_the_envelope(int callerGroup, int maxLevel, bool allowed)
    {
        var context = NewContext();
        if (callerGroup != 999)
        {
            context.User = HomePort.Web.Auth.Sessions.CreatePrincipal(1, "someone", callerGroup, "sid");
        }

        var result = await CompatAccess.CheckAsync(maxLevel, new DefaultEndpointFilterInvocationContext(context), _ => ValueTask.FromResult<object?>("reached"));

        if (allowed)
        {
            Assert.Equal("reached", result);
        }
        else
        {
            var (status, _, body) = await ExecuteAsync(Assert.IsAssignableFrom<IResult>(result));
            Assert.Equal(401, status);
            Assert.Contains("Not Authorized", body, StringComparison.Ordinal);
        }
    }

    private static DefaultHttpContext NewContext()
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        return new DefaultHttpContext { RequestServices = services };
    }

    private static async Task<(int Status, string? ContentType, string Body)> ExecuteAsync(IResult result)
    {
        var context = NewContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, context.Response.ContentType, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }
}
