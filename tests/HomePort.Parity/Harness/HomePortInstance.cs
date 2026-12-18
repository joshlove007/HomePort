using System.Net;
using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Parity;

/// <summary>
/// HomePort in memory (production settings) with its own data folder, seeded with the same <see cref="FakeInstall"/>
/// as the Organizr containers. Requests arrive from 127.0.0.1, like a reverse proxy on the same host, so HomePort
/// honours <c>X-Forwarded-*</c> the way Organizr does.
/// </summary>
public sealed class HomePortInstance(string dataPath) : WebApplicationFactory<Program>
{
    public string DataPath { get; } = dataPath;

    /// <summary>A client that keeps no cookies and follows no redirects, so every Set-Cookie and Location is visible.</summary>
    public HttpClient CreateParityClient() =>
        CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

    /// <summary>
    /// Writes the fake install straight into the database, the way the importer stores an Organizr install
    /// (docs/import.md): the <c>compat</c> settings section's <c>uuid</c> (the session cookie's name) and the
    /// <c>compat.organizrHash</c> and <c>compat.apiKey</c> secrets, then groups, categories, users and tabs.
    /// </summary>
    public async Task SeedAsync(FakeInstall install, CancellationToken cancellationToken)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = DateTime.UtcNow;

        // The names the importer writes (docs/import.md), from the code that reads them.
        await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(CompatSettings.Section, new CompatSettings { Uuid = install.Uuid }, cancellationToken);
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await secrets.SetAsync(CompatKeys.HashSecret, install.OrganizrHash, cancellationToken);
        await secrets.SetAsync(CompatKeys.ApiKeySecret, install.ApiKey, cancellationToken);

        // HomePort creates the built-in groups itself; give them the install's names, images and default flag.
        foreach (var fake in FakeInstall.BuiltInGroups)
        {
            var group = await db.Groups.FindAsync([fake.GroupId], cancellationToken) ?? db.Groups.Add(new Group { Id = fake.GroupId, Name = fake.Name }).Entity;
            group.Name = fake.Name;
            group.Image = fake.Image;
            group.IsDefault = fake.IsDefault;
        }

        db.Groups.AddRange(install.CustomGroups.Select(g => new Group { Id = g.GroupId, Name = g.Name, Image = g.Image }));
        db.Categories.AddRange(
            new[] { FakeInstall.Unsorted }.Concat(install.Categories).Select(c => new Category
            {
                CategoryId = c.CategoryId,
                Name = c.Name,
                Order = c.Order,
                Image = c.Image,
                IsDefault = c.IsDefault,
            }));

        var hasher = new PasswordHasher<User>();
        foreach (var fake in install.Users)
        {
            var user = new User { Username = fake.Username, Email = fake.Email, GroupId = fake.GroupId, Created = now };
            user.PasswordHash = hasher.HashPassword(user, fake.Password);
            db.Users.Add(user);
            await db.SaveChangesAsync(cancellationToken);
        }

        foreach (var fake in FakeInstall.BuiltInTabs.Concat(install.Tabs))
        {
            db.Tabs.Add(new Tab
            {
                Name = fake.Name,
                Url = fake.Url,
                CategoryId = fake.CategoryId,
                GroupId = fake.GroupId,
                Enabled = fake.Enabled,
                Type = fake.Type,
                Image = fake.Image,
                Order = fake.Order,
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("HomePort:DataPath", DataPath);
        builder.ConfigureTestServices(services => services.AddTransient<IStartupFilter, LoopbackPeer>());
    }

    // The in-memory server leaves the peer address empty; a real proxy on the same host connects from loopback.
    private sealed class LoopbackPeer : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress ??= IPAddress.Loopback;
                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
