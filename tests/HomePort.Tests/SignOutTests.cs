using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Tests;

public sealed partial class SignOutTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public SignOutTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<bool> IsRevokedAsync(User user)
    {
        var revoked = false;
        await _factory.UpdateAsync(async db => revoked = await db.Sessions.Where(s => s.UserId == user.Id).AllAsync(s => s.Revoked, Ct));
        return revoked;
    }

    private static async Task<string> SignOutTokenAsync(HttpClient client)
    {
        var html = await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct);
        Assert.Contains("<form method=\"post\" action=\"/signout\">", html, StringComparison.Ordinal);
        return WebUtility.HtmlDecode(TokenInput().Match(html).Groups["value"].Value);
    }

    [Fact]
    public async Task Posting_the_user_menu_form_ends_the_session_and_goes_home()
    {
        var user = await _factory.AddUserAsync("leaving-user", GroupLevels.User);
        using var client = await _factory.SignedInClientAsync(user);
        var token = await SignOutTokenAsync(client);
        Assert.NotEmpty(token);

        using var response = await client.PostAsync(
            new Uri("/signout", UriKind.Relative),
            new FormUrlEncodedContent([new("__RequestVerificationToken", token)]),
            Ct);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith("homeport_session=;", StringComparison.Ordinal));
        Assert.True(await IsRevokedAsync(user));
    }

    [Fact]
    public async Task Without_a_post_and_a_valid_token_nobody_is_signed_out()
    {
        var user = await _factory.AddUserAsync("staying-user", GroupLevels.User);
        using var client = await _factory.SignedInClientAsync(user);

        using var get = await client.GetAsync(new Uri("/signout", UriKind.Relative), Ct);
        using var forged = await client.PostAsync(new Uri("/signout", UriKind.Relative), new FormUrlEncodedContent([new("__RequestVerificationToken", "forged")]), Ct);

        Assert.NotEqual(HttpStatusCode.Redirect, get.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.False(await IsRevokedAsync(user));
        Assert.Contains("staying-user", await client.GetStringAsync(new Uri("/", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [GeneratedRegex("""<input(?=[^>]*name="__RequestVerificationToken")[^>]*value="(?<value>[^"]+)"[^>]*>""")]
    private static partial Regex TokenInput();
}
