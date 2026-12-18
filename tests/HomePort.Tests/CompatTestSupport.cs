using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>Calls a compat route and reads Organizr's envelope.</summary>
internal static class CompatCalls
{
    public static Task<CompatResult> GetAsync(HttpClient client, string path) =>
        SendAsync(client, new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative)));

    public static Task<CompatResult> PostAsync(HttpClient client, string path, object body) =>
        SendAsync(client, new HttpRequestMessage(HttpMethod.Post, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) });

    public static Task<CompatResult> PutAsync(HttpClient client, string path, object body) =>
        SendAsync(client, new HttpRequestMessage(HttpMethod.Put, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body) });

    public static Task<CompatResult> DeleteAsync(HttpClient client, string path) =>
        SendAsync(client, new HttpRequestMessage(HttpMethod.Delete, new Uri(path, UriKind.Relative)));

    public static async Task<CompatResult> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken))
        {
            var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                Assert.Empty(text);
                return new CompatResult(response.StatusCode, null, null, default);
            }

            Assert.Equal("application/json; charset=UTF-8", response.Content.Headers.ContentType?.ToString());
            var envelope = JsonElement.Parse(text).GetProperty("response");
            return new CompatResult(
                response.StatusCode,
                envelope.GetProperty("result").GetString(),
                envelope.GetProperty("message").GetString(),
                envelope.GetProperty("data"));
        }
    }

    public static async Task<T> QueryAsync<T>(this HomePortFactory factory, Func<HomePortDb, Task<T>> query)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }

    public static Task<List<AuditEntry>> AuditAsync(this HomePortFactory factory, string action) =>
        factory.QueryAsync(db => db.AuditLog.Where(a => a.Action == action).ToListAsync());

    public static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 13, 50)];
}

internal sealed record CompatResult(HttpStatusCode Status, string? Result, string? Message, JsonElement Data)
{
    public void AssertError(HttpStatusCode status, string message)
    {
        Assert.Equal(status, Status);
        Assert.Equal("error", Result);
        Assert.Equal(message, Message);
    }

    public void AssertSuccess(string? message, HttpStatusCode status = HttpStatusCode.OK)
    {
        Assert.Equal(status, Status);
        if (status == HttpStatusCode.NoContent)
        {
            // No body to check: Kestrel drops it, as web servers do behind Organizr.
            return;
        }

        Assert.Equal("success", Result);
        Assert.Equal(message, Message);
    }
}
