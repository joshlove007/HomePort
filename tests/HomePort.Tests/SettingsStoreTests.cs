using HomePort.Data;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests;

public sealed class SettingsStoreTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public SettingsStoreTests(HomePortFactory factory) => _factory = factory;

    [Fact]
    public async Task Saved_settings_round_trip()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<SettingsStore>();
        var cancel = TestContext.Current.CancellationToken;

        await settings.SaveAsync("example", new ExampleSettings { Host = "ldaps://dc1", Port = 636, Enabled = true }, cancel);
        await settings.SaveAsync("example", new ExampleSettings { Host = "ldaps://dc2", Port = 636, Enabled = true }, cancel);
        var loaded = await settings.GetAsync<ExampleSettings>("example", cancel);

        Assert.Equal("ldaps://dc2", loaded.Host);
        Assert.Equal(636, loaded.Port);
        Assert.True(loaded.Enabled);
    }

    [Fact]
    public async Task A_save_is_written_even_when_this_context_last_saved_the_same_value()
    {
        // Two long-lived scopes, like two admins' Blazor circuits.
        await using var a = _factory.Services.CreateAsyncScope();
        await using var b = _factory.Services.CreateAsyncScope();
        var first = a.ServiceProvider.GetRequiredService<SettingsStore>();
        var second = b.ServiceProvider.GetRequiredService<SettingsStore>();
        var cancel = TestContext.Current.CancellationToken;

        await first.SaveAsync("two-circuits", new ExampleSettings { Port = 50 }, cancel);
        await second.SaveAsync("two-circuits", new ExampleSettings { Port = 60 }, cancel);
        await first.SaveAsync("two-circuits", new ExampleSettings { Port = 50 }, cancel);

        await using var fresh = _factory.Services.CreateAsyncScope();
        Assert.Equal(50, (await fresh.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<ExampleSettings>("two-circuits", cancel)).Port);
    }

    [Fact]
    public async Task A_missing_section_gives_the_class_defaults()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        var loaded = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<ExampleSettings>("never-saved", TestContext.Current.CancellationToken);

        Assert.Equal("ldap://localhost", loaded.Host);
        Assert.Equal(389, loaded.Port);
    }

    [Fact]
    public async Task Unknown_properties_in_stored_json_are_ignored()
    {
        await _factory.UpdateAsync(async db =>
        {
            db.Settings.Add(new SettingsSection { Name = "older", Json = """{"host":"ldaps://dc3","removedSetting":true,"port":1636}""", Updated = DateTime.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        await using var scope = _factory.Services.CreateAsyncScope();

        var loaded = await scope.ServiceProvider.GetRequiredService<SettingsStore>().GetAsync<ExampleSettings>("older", TestContext.Current.CancellationToken);

        Assert.Equal("ldaps://dc3", loaded.Host);
        Assert.Equal(1636, loaded.Port);
        Assert.False(loaded.Enabled);
    }

    private sealed class ExampleSettings
    {
        public string Host { get; set; } = "ldap://localhost";

        public int Port { get; set; } = 389;

        public bool Enabled { get; set; }
    }
}
