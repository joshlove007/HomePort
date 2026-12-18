using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
/// get a real session cookie without the (not yet built) sign-in flows, and <c>/test/signout</c> to end it.
/// </summary>
public sealed class HomePortFactory : WebApplicationFactory<Program>
{
    private readonly TempDirectory _data = new();

    public string DataPath => _data.Path;

    /// <summary>Request header that sets the connection's remote address, as a real client or proxy would have.</summary>
    public const string RemoteAddressHeader = "X-Test-Remote-Address";

    public string DatabasePath => Path.Combine(DataPath, DatabaseSetup.DatabaseFileName);

    /// <summary>Extra configuration, for example <c>("HomePort:TrustedProxyNetworks:0", "10.0.0.0/8")</c>.</summary>
    public (string Key, string Value)[] Settings { get; init; } = [];

    /// <summary>Everything the app logged.</summary>
    public ListLoggerProvider Logs { get; } = new();

    /// <summary>Test-only service changes, applied after the app's own registrations.</summary>
    public Action<IServiceCollection>? TestServices { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("HomePort:DataPath", _data.Path);
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        CreateDatabaseFromModelIfAheadOfMigrations();
        builder.ConfigureLogging(logging => logging.AddProvider(Logs));
        builder.ConfigureTestServices(services =>
        {
            services.AddTransient<IStartupFilter, TestHooksStartupFilter>();
            services.ConfigureDbContext<HomePortDb>(options => options.ConfigureWarnings(warnings => warnings.Ignore(RelationalEventId.PendingModelChangesWarning)));
            // Sign-ins sync profile pictures; tests never download them from the internet (classes can supply their own stub).
            services.AddHttpClient<HomePort.Web.Users.Avatars.AvatarHttp>().ConfigurePrimaryHttpMessageHandler(() => new Avatars.StubHttpHandler());
            ConfigureServices?.Invoke(services);
            TestServices?.Invoke(services);
        });
    }

    /// <summary>Extra service registrations for one test class, for example a fake <c>LdapGateway</c>.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>
    /// Feature branches change entities without adding migrations (the coordinator adds them after merging). Until then
    /// a fresh test database is created from the model and marked as migrated, so tests see the new columns. Once the
    /// migration exists this does nothing.
    /// </summary>
    private void CreateDatabaseFromModelIfAheadOfMigrations()
    {
        if (File.Exists(DatabasePath))
        {
            return;
        }

        using var db = new HomePortDb(new DbContextOptionsBuilder<HomePortDb>().UseSqlite($"Data Source={DatabasePath};Pooling=False").Options);
        if (!db.Database.HasPendingModelChanges())
        {
            return;
        }

        db.Database.EnsureCreated();
        var history = db.GetService<IHistoryRepository>();
        db.Database.ExecuteSqlRaw(history.GetCreateIfNotExistsScript());
        foreach (var migration in db.Database.GetMigrations())
        {
            db.Database.ExecuteSqlRaw(history.GetInsertScript(new HistoryRow(migration, ProductInfo.GetVersion())));
        }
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

    private sealed class TestHooksStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            // Not app.Map: that would set PathBase, and with it the cookie path.
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(RemoteAddressHeader, out var remote))
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(remote.ToString());
                }

                if (context.Request.Path == "/test/signout")
                {
                    // This runs before the app's authentication middleware, so read the cookie here.
                    if ((await context.AuthenticateAsync()).Principal is { } principal)
                    {
                        context.User = principal;
                    }

                    await Sessions.EndAsync(context);
                    return;
                }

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

/// <summary>
/// Collects log entries in memory so tests can assert on them. An entry's message ends with the logged exception: its
/// <c>ToString()</c> (stack included) and, in case a type overrides that, the type, message and data of it and of every
/// inner exception, so assertions that a secret never reaches the log cover exceptions too.
/// </summary>
public sealed class ListLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<(LogLevel Level, string Category, string Message)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Category, string Message)> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new ListLogger(this, categoryName);

    public void Dispose()
    {
    }

    /// <summary>Everything a logged exception carries that a logger could write out.</summary>
    internal static string Describe(Exception exception)
    {
        var text = new System.Text.StringBuilder().AppendLine(exception.ToString());
        var pending = new Stack<Exception>([exception]);
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current))
            {
                continue;
            }

            text.Append(CultureInfo.InvariantCulture, $"{current.GetType().FullName}: {current.Message}");
            foreach (System.Collections.DictionaryEntry item in current.Data)
            {
                text.Append(CultureInfo.InvariantCulture, $" [{item.Key}={item.Value}]");
            }

            text.AppendLine();
            IEnumerable<Exception> inner = current is AggregateException aggregate ? aggregate.InnerExceptions
                : current.InnerException is { } one ? [one]
                : [];
            foreach (var next in inner.Reverse())
            {
                pending.Push(next);
            }
        }

        return text.ToString();
    }

    private sealed class ListLogger(ListLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._entries.Enqueue((logLevel, category, exception is null ? formatter(state, exception) : $"{formatter(state, exception)}{Environment.NewLine}{Describe(exception)}"));
    }
}

/// <summary>Calls a homepage data route as homepage.js does, with the header those routes require.</summary>
internal static class HomepageCalls
{
    public static async Task<HttpResponseMessage> GetHomepageDataAsync(this HttpClient client, Uri path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(HomePort.Web.Homepage.HomepageEndpoints.RequestHeader, "1");
        return await client.SendAsync(request, cancellationToken);
    }
}