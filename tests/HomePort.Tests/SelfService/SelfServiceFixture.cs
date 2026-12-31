using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using HomePort.Web.Mail;
using HomePort.Web.SelfService;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.SelfService;

/// <summary>A HomePort instance (with the fake directory) whose email goes to a <see cref="FakeSmtpServer"/>, shared by one test class.</summary>
public sealed partial class SelfServiceFixture : IAsyncDisposable
{
    public const string PortalUrl = "https://homeport.example.test";

    public SigninFixture Signin { get; } = new();

    internal FakeSmtpServer Smtp { get; } = new();

    public HomePortFactory Factory => Signin.Factory;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Email through the fake server, without TLS or sign-in; links point at <see cref="PortalUrl"/>.</summary>
    public Task UseMailAsync() => Signin.SaveAsync(MailSettings.Section, new MailSettings
    {
        Host = "127.0.0.1",
        Port = Smtp.Port,
        Security = MailSettings.SecurityNone,
        FromAddress = "homeport@example.test",
        PortalUrl = PortalUrl,
    });

    internal Task UseSelfServiceAsync(SelfServiceSettings settings) => Signin.SaveAsync(SelfServiceSettings.Section, settings);

    public Task<User> AddUserAsync(string username, string? password, int groupId = GroupLevels.User, string? email = null, Action<User>? change = null) =>
        Signin.AddUserAsync(username, password, groupId, email, change);

    /// <summary>GETs <paramref name="path"/> from <paramref name="ip"/>; the HTML, entities decoded.</summary>
    public static async Task<string> GetPageAsync(HttpClient client, string ip, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var response = await client.SendAsync(request, Cancel);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Cancel));
    }

    /// <summary>Loads <paramref name="formPage"/> for an antiforgery token, then posts form <paramref name="handler"/> to <paramref name="path"/>.</summary>
    public static async Task<HttpResponseMessage> PostPageAsync(HttpClient client, string ip, string path, string handler, (string Key, string Value)[] fields, string? formPage = null)
    {
        using var get = new HttpRequestMessage(HttpMethod.Get, new Uri(formPage ?? path, UriKind.Relative));
        get.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var page = await client.SendAsync(get, Cancel);
        var html = await page.Content.ReadAsStringAsync(Cancel);
        return await SigninFixture.PostFormAsync(client, ip, new Uri(path, UriKind.Relative), html, handler, fields);
    }

    public static async Task<string> TextAsync(HttpResponseMessage response)
    {
        using (response)
        {
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(Cancel));
        }
    }

    /// <summary>The page's card (what people read), without anything per request around it.</summary>
    public static string Card(string html) => CardPattern().Match(html).Value;

    /// <summary>The token in a link from an email.</summary>
    public static string TokenIn(string body) => TokenPattern().Match(body).Groups[1].Value;

    public Task<List<AuditEntry>> AuditAsync(string action) =>
        Signin.WithScopeAsync(services => services.GetRequiredService<HomePortDb>().AuditLog.AsNoTracking()
            .Where(a => a.Action == action).OrderBy(a => a.Id).ToListAsync(Cancel));

    /// <summary>
    /// Waits for an audit entry the background email work writes. Returns as soon as it's there; the limit only turns
    /// one that never comes into a failure instead of a hang.
    /// </summary>
    public async Task<AuditEntry> WaitForAuditAsync(string action, Func<AuditEntry, bool> match)
    {
        var until = DateTime.UtcNow.AddMinutes(2);
        while (DateTime.UtcNow < until)
        {
            if ((await AuditAsync(action)).FirstOrDefault(match) is { } entry)
            {
                return entry;
            }

            await Task.Delay(25, Cancel);
        }

        throw new TimeoutException($"No {action} audit entry.");
    }

    public async ValueTask DisposeAsync()
    {
        await Smtp.DisposeAsync();
        Signin.Dispose();
    }

    [GeneratedRegex("<section class=\"ow-signin-card hp-signin\"[\\s\\S]*?</section>")]
    private static partial Regex CardPattern();

    [GeneratedRegex("token=([A-Za-z0-9_-]+)")]
    private static partial Regex TokenPattern();
}
