using System.Data.Common;
using System.Net;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Web.Auth;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Dock;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.Oidc;

/// <summary>HomePort whose OIDC calls go to a <see cref="FakeIdp"/>, with helpers to configure a provider and sign in.</summary>
internal sealed class OidcTestApp : IDisposable
{
    private readonly HomePortFactory _root;

    /// <param name="publicUrl">HomePort's public address (<c>HomePort:PublicUrl</c>), for what depends on it.</param>
    public OidcTestApp(string? publicUrl = null)
    {
        _root = publicUrl is null ? new() : new() { Settings = [("HomePort:PublicUrl", publicUrl)] };
        App = _root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<OidcHttp>().ConfigurePrimaryHttpMessageHandler(() => Idp);
            services.AddHttpClient<OidcSignOutProbe>().ConfigurePrimaryHttpMessageHandler(() => Idp);
            services.AddHttpClient<ShipFeed>().ConfigurePrimaryHttpMessageHandler(() => Ship);
            services.AddHttpClient(nameof(ShipActivity)).ConfigurePrimaryHttpMessageHandler(() => Ship);
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<ShipClaimValues>(ClaimValues);
            services.AddSingleton<LdapGateway>(Ldap);
            services.AddSingleton(new DockFetchSettings(TimeSpan.FromMinutes(5), (_, _) => new KeptHandler(DockApp ?? new NoDockApp())));
            // Tests read SHIP themselves, when they say so.
            services.Remove(services.Single(s => s.ImplementationType == typeof(ShipSyncWorker)));
            services.Remove(services.Single(s => s.ImplementationType == typeof(ShipActivityWorker)));
            services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(Saves, Reads, Writes));
        }));
        App.Services.GetRequiredService<SignInHooks>().OnSignedIn((signIn, _) =>
        {
            SignIns.Add(signIn);
            return Task.CompletedTask;
        });
    }

    public WebApplicationFactory<Program> App { get; }

    public FakeIdp Idp { get; } = new();

    /// <summary>The directory, which knows nobody until a test adds them.</summary>
    public FakeLdapGateway Ldap { get; } = new();

    /// <summary>SHIP's directory feed, at the same address as <see cref="Idp"/>.</summary>
    public FakeShipFeed Ship { get; } = new();

    /// <summary>What SHIP says its groups claim sends; nothing unless set, as it is for now.</summary>
    public FakeClaimValues ClaimValues { get; } = new();

    /// <summary>What answers when HomePort reads a Dock app; nothing unless set.</summary>
    public HttpMessageHandler? DockApp { get; set; }

    /// <summary>Runs <see cref="SaveHook.Before"/> as any of the app's database contexts starts saving.</summary>
    public SaveHook Saves { get; } = new();

    /// <summary>Runs <see cref="ReadHook.Before"/> as any of them starts reading.</summary>
    public ReadHook Reads { get; } = new();

    /// <summary>Runs <see cref="WriteLockHook.Before"/> as any of them is about to take the write lock.</summary>
    public WriteLockHook Writes { get; } = new();

    public IServiceScopeFactory Scopes => App.Services.GetRequiredService<IServiceScopeFactory>();

    /// <summary>HomePort's clock; move it forward to make a sign-in late.</summary>
    public ShiftedTime Time { get; } = new();

    public List<SignInEvent> SignIns { get; } = [];

    public ListLoggerProvider Logs => _root.Logs;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Enables OIDC with <paramref name="providerId"/> pointing at the fake provider, its client secret stored.</summary>
    /// <summary>Sensitive actions stop asking for a second factor, for tests about something else (docs/sso.md).</summary>
    public async Task NoSecondFactorAsync()
    {
        await using var scope = App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(StepUpSettings.Section, new StepUpSettings { Required = false }, Ct);
    }

    public async Task ConfigureAsync(string providerId = "keycloak", Action<OidcSettings>? global = null, Action<OidcProviderSettings>? provider = null)
    {
        var settings = new OidcSettings { Enabled = true };
        var providerSettings = new OidcProviderSettings();
        providerSettings.Enabled = true;
        providerSettings.ClientId = FakeIdp.ClientId;
        providerSettings.DiscoveryUrl = FakeIdp.DiscoveryUrl;
        providerSettings.ClientAuth = OidcProviderSettings.AuthSecret;
        provider?.Invoke(providerSettings);
        global?.Invoke(settings);

        await using var scope = App.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        await store.SaveAsync(OidcSettings.Section, settings, Ct);
        await store.SaveAsync(OidcProviderSettings.SectionFor(providerId), providerSettings, Ct);
        await scope.ServiceProvider.GetRequiredService<SecretStore>().SetAsync(OidcProviderSettings.SecretName(providerId), FakeIdp.ClientSecret, Ct);
    }

    public HttpClient Client() => App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>The same with its cookies in <paramref name="cookies"/>, so a test can take one away.</summary>
    public HttpClient Client(CookieContainer cookies) => App.CreateDefaultClient(new CookieContainerHandler(cookies));

    /// <summary>A client with a session for <paramref name="user"/>, through the test-only sign-in endpoint.</summary>
    public async Task<HttpClient> SignedInClientAsync(User user, CookieContainer? cookies = null)
    {
        var client = cookies is null ? Client() : Client(cookies);
        using var response = await client.GetAsync(new Uri($"/test/signin?user={user.Id}", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>The account's security stamp, as when its owner has just confirmed it's them (<see cref="SignInProof"/>).</summary>
    public Task<string> StampAsync(int? userId) => WithDbAsync(db => db.Users.Where(u => u.Id == userId).Select(u => u.SecurityStamp).SingleAsync(Ct));

    public string DatabasePath => _root.DatabasePath;

    public string SecretFilesPath => _root.SecretFilesPath;

    /// <summary>The whole round trip: authorize, the person approves at the provider, the callback.</summary>
    public async Task<HttpResponseMessage> SignInAsync(HttpClient client, string providerId = "keycloak")
    {
        var authorizeUrl = await StartAsync(client, providerId);
        var code = Idp.Approve(authorizeUrl);
        var state = QueryHelpers.ParseQuery(authorizeUrl.Query)["state"].ToString();
        return await client.GetAsync(new Uri($"/api/v2/oidc/{providerId}/callback?code={code}&state={state}", UriKind.Relative), Ct);
    }

    public static async Task<Uri> StartAsync(HttpClient client, string providerId = "keycloak")
    {
        using var start = await client.GetAsync(new Uri($"/api/v2/oidc/{providerId}/authorize", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        return start.Headers.Location!;
    }

    public async Task<User> AddUserAsync(string username, int groupId, string? email = null, Action<User>? change = null)
    {
        // Imported by default: the kind of account a first sign-in may link to automatically.
        var user = new User { Username = username, Email = email, GroupId = groupId, Created = DateTime.UtcNow, AuthSource = "import", IdentifiersTrusted = true };
        change?.Invoke(user);
        await WithDbAsync(async db =>
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(Ct);
            return user;
        });
        return user;
    }

    public async Task<T> WithDbAsync<T>(Func<HomePortDb, Task<T>> work)
    {
        await using var scope = App.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }

    public void Dispose()
    {
        _root.Dispose();
        Idp.DisposeKey();
    }
}

/// <summary>An address nothing answers at.</summary>
internal sealed class NoDockApp : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new HttpRequestException("No Dock app in this test.");
}

/// <summary>The real clock plus an offset tests can move.</summary>
internal sealed class FakeClaimValues : ShipClaimValues
{
    public Func<ShipGroup, IReadOnlyList<string>?>? Says { get; set; }

    public override IReadOnlyList<string>? Of(ShipGroup group) => Says is { } says ? says(group) : base.Of(group);
}

internal sealed class ShiftedTime : TimeProvider
{
    public TimeSpan Offset { get; set; }

    /// <summary>Somebody setting the clock: no time passes.</summary>
    public TimeSpan ClockSet { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset + ClockSet;

    public override long GetTimestamp() => base.GetTimestamp() + (long)(Offset.TotalSeconds * TimestampFrequency);
}

/// <summary>Lets a test act at the moment the app reads, to race it.</summary>
internal sealed class ReadHook : DbCommandInterceptor
{
    /// <summary>Gets the command's text.</summary>
    public Func<string, Task>? Before { get; set; }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (Before is { } before)
        {
            await before(command.CommandText);
        }

        return result;
    }
}

/// <summary>Lets a test act right before the app takes the write lock (a serializable transaction), the last moment something else can be saved first.</summary>
internal sealed class WriteLockHook : DbTransactionInterceptor
{
    public Func<Task>? Before { get; set; }

    public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    {
        if (eventData.IsolationLevel == System.Data.IsolationLevel.Serializable && Before is { } before)
        {
            await before();
        }

        return result;
    }
}

/// <summary>Lets a test act at the moment the app saves, for example to fail it or to race it.</summary>
internal sealed class SaveHook : SaveChangesInterceptor
{
    public Func<DbContextEventData, Task>? Before { get; set; }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (Before is { } before)
        {
            await before(eventData);
        }

        return result;
    }
}