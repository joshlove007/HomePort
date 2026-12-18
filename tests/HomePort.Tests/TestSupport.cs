using System.Globalization;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

/// <summary>A scratch directory deleted after the test.</summary>
public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "homeport-tests-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        // Pooled SQLite connections keep the database file open, which stops the delete on Windows.
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>
/// HomePort in memory with its own data folder. Adds a test-only <c>/test/signin?user=&lt;id&gt;</c> endpoint so tests can
/// get a real session cookie without the (not yet built) sign-in flows.
/// </summary>
public sealed class HomePortFactory : WebApplicationFactory<Program>
{
    private readonly TempDirectory _data = new();

    public string DataPath => _data.Path;

    public string DatabasePath => Path.Combine(DataPath, DatabaseSetup.DatabaseFileName);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("HomePort:DataPath", _data.Path);
        builder.ConfigureTestServices(services => services.AddTransient<IStartupFilter, TestSignInStartupFilter>());
    }

    public async Task<User> AddUserAsync(string username, int groupId)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var user = new User { Username = username, GroupId = groupId, Created = DateTime.UtcNow };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    public async Task UpdateAsync(Func<HomePortDb, Task> change)
    {
        await using var scope = Services.CreateAsyncScope();
        await change(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }

    /// <summary>A client holding a fresh session cookie for <paramref name="user"/>. Redirects aren't followed.</summary>
    public async Task<HttpClient> SignedInClientAsync(User user)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative));
        response.EnsureSuccessStatusCode();
        return client;
    }

    public HttpClient AnonymousClient() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _data.Dispose();
        }
    }

    private sealed class TestSignInStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // Not app.Map: that would set PathBase, and with it the cookie path.
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path != "/test/signin")
                {
                    await nextMiddleware(context);
                    return;
                }

                var db = context.RequestServices.GetRequiredService<HomePortDb>();
                var id = int.Parse(context.Request.Query["user"]!, CultureInfo.InvariantCulture);
                var user = await db.Users.FindAsync(id) ?? throw new InvalidOperationException($"No user {id}");
                await Sessions.StartAsync(context, user, TimeSpan.FromHours(1));
            });
            next(app);
        };
    }
}
