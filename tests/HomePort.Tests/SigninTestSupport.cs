using System.Net;
using System.Text.RegularExpressions;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>
/// Stands in for the directory: accepts the bind names and passwords in <see cref="Accounts"/> and, after such a bind,
/// finds <see cref="People"/> by login name. Anonymous binds work but find nobody, as with Active Directory.
/// </summary>
internal sealed class FakeLdapGateway : LdapGateway
{
    public Dictionary<string, string> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, LdapPerson> People { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Ambiguous { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> FailedLookups { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When set, every bind answers with this (for example <see cref="LdapBindStatus.Unreachable"/>).</summary>
    public LdapBindStatus? Outage { get; set; }

    public List<(string Name, LdapLookup? Lookup)> Binds { get; } = [];

    /// <summary>The servers each bind was told to use.</summary>
    public List<string> BoundHosts { get; } = [];

    /// <summary>Runs while a bind is "in flight", for example to change the settings meanwhile.</summary>
    public Func<Task>? DuringBind { get; set; }

    /// <summary>
    /// Groups people are in only through other groups, by login name: added to <see cref="LdapPerson.Groups"/> when a
    /// lookup asks for nested groups (Active Directory's in-chain rule).
    /// </summary>
    public Dictionary<string, LdapGroup[]> NestedGroups { get; } = new(StringComparer.OrdinalIgnoreCase);

    public override async Task<LdapBindResult> BindAsync(LdapSettings settings, string name, string password, LdapLookup? lookup, CancellationToken cancellationToken)
    {
        lock (Binds)
        {
            Binds.Add((name, lookup));
            BoundHosts.Add(string.Join(',', settings.Hosts));
        }

        if (DuringBind is { } during)
        {
            await during();
        }

        if (Outage is { } status)
        {
            return new LdapBindResult(status, "synthetic directory error");
        }

        if (name.Length > 0 && (!Accounts.TryGetValue(name, out var expected) || expected != password))
        {
            return new LdapBindResult(LdapBindStatus.InvalidCredentials, "Invalid Credentials");
        }

        // Like Active Directory: an anonymous bind succeeds, but it may not read anyone's entry.
        if (name.Length == 0)
        {
            return new LdapBindResult(LdapBindStatus.Ok);
        }

        if (lookup?.LoginName is { } failed && FailedLookups.Contains(failed))
        {
            return new LdapBindResult(LdapBindStatus.Ok) { SearchNotFound = false };
        }
        if (lookup?.LoginName is { } ambiguous && lookup.Unique && Ambiguous.Contains(ambiguous))
        {
            return new LdapBindResult(LdapBindStatus.Ok) { SearchNotFound = false };
        }
        var person = lookup?.LoginName is { } login && People.TryGetValue(login, out var found)
            ? found with { Photo = lookup.IncludePhoto ? found.Photo : null, PhotoRead = lookup.IncludePhoto, Groups = GroupsFor(login, found.Groups, lookup.Groups) }
            : null;
        return new LdapBindResult(LdapBindStatus.Ok, null, person) { SearchNotFound = lookup is null ? null : person is null };
    }

    // Groups only when asked for, like the real lookup; a person stored without groups is one whose groups can't be read.
    private LdapGroups? GroupsFor(string login, LdapGroups? direct, LdapGroupQuery? query) =>
        query is null || direct is null ? null
        : query.Nested && NestedGroups.TryGetValue(login, out var nested) ? direct with { Items = [.. direct.Items, .. nested] }
        : direct;
}

/// <summary>A HomePort instance whose directory is <see cref="FakeLdapGateway"/>, shared by one test class.</summary>
public sealed partial class SigninFixture : IDisposable
{
    public SigninFixture()
    {
        Factory = new HomePortFactory { ConfigureServices = services => services.AddSingleton<LdapGateway>(Ldap) };
    }

    public HomePortFactory Factory { get; }

    internal FakeLdapGateway Ldap { get; } = new();

    private static int _nextIp;

    /// <summary>A client address no other test uses, so per-IP lockouts don't leak between tests.</summary>
    public static string NewIp()
    {
        var n = Interlocked.Increment(ref _nextIp);
        return $"10.20.{n / 250}.{(n % 250) + 1}";
    }

    public async Task<User> AddUserAsync(string username, string? password, int groupId = GroupLevels.User, string? email = null, Action<User>? change = null)
    {
        User user = null!;
        await Factory.UpdateAsync(async db =>
        {
            user = new User { Username = username, Email = email, GroupId = groupId, Created = DateTime.UtcNow };
            if (password is not null)
            {
                user.PasswordHash = LocalPasswords.Hash(user, password);
            }

            change?.Invoke(user);
            db.Users.Add(user);
            await db.SaveChangesAsync();
        });
        return user;
    }

    public async Task SaveAsync<T>(string section, T value)
        where T : class
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(section, value);
    }

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public async Task<User> ReloadAsync(int userId) =>
        await WithScopeAsync(services => services.GetRequiredService<HomePortDb>().Users.FindAsync(userId).AsTask()) ?? throw new InvalidOperationException();

    /// <summary>POST /api/v2/login with a form body, from <paramref name="ip"/>.</summary>
    public static async Task<HttpResponseMessage> CompatLoginAsync(HttpClient client, string ip, params (string Key, string Value)[] fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/api/v2/login", UriKind.Relative))
        {
            Content = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))),
        };
        request.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    /// <summary>Loads the sign-in page and posts <paramref name="fields"/> as form <paramref name="handler"/>, the way a browser would.</summary>
    public static async Task<HttpResponseMessage> PostSignInPageAsync(HttpClient client, string ip, string query, string handler, params (string Key, string Value)[] fields)
    {
        var url = new Uri("/signin" + query, UriKind.Relative);
        using var get = new HttpRequestMessage(HttpMethod.Get, url);
        get.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        using var page = await client.SendAsync(get, TestContext.Current.CancellationToken);
        var html = await page.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return await PostFormAsync(client, ip, url, html, handler, fields);
    }

    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string ip, Uri url, string html, string handler, params (string Key, string Value)[] fields)
    {
        var token = AntiforgeryToken().Match(html).Groups[1].Value;
        using var post = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(
                [new("_handler", handler), new("__RequestVerificationToken", WebUtility.HtmlDecode(token)), .. fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value))]),
        };
        post.Headers.Add(HomePortFactory.RemoteAddressHeader, ip);
        return await client.SendAsync(post, TestContext.Current.CancellationToken);
    }

    /// <summary>A <c>homeport_session=...</c> pair renamed as a browser sends it over https (<c>__Host-homeport_session</c>).</summary>
    public static string OverHttps(string cookie) =>
        cookie.StartsWith(AuthSetup.CookieName + "=", StringComparison.Ordinal) ? SessionCookie.SecureName + cookie[AuthSetup.CookieName.Length..] : cookie;

    public static IEnumerable<string> SetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];

    /// <summary>The value of the first Set-Cookie for a cookie whose name starts with <paramref name="prefix"/>.</summary>
    public static (string Name, string Value)? FindCookie(HttpResponseMessage response, string prefix) =>
        SetCookies(response)
            .Select(header => header.Split(';')[0].Split('=', 2))
            .Where(pair => pair[0].StartsWith(prefix, StringComparison.Ordinal) && pair[1].Length > 0)
            .Select(pair => (pair[0], pair[1]))
            .Cast<(string, string)?>()
            .FirstOrDefault();

    public void Dispose() => Factory.Dispose();

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
