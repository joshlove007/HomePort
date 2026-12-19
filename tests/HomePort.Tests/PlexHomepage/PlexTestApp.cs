using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Plex;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.PlexHomepage;

/// <summary>HomePort with the Plex widget pointed at a <see cref="FakePlex"/>.</summary>
internal sealed class PlexTestApp : IDisposable
{
    public PlexTestApp()
    {
        Factory = new HomePortFactory
        {
            TestServices = services =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    services.AddHttpClient(IntegrationHttp.ClientName("plex", tls)).ConfigurePrimaryHttpMessageHandler(() => Fake);
                }

                // Far beyond the fake's instant answer, so a busy machine can't turn one into a timeout; the stalled-answer
                // test sets a short one.
                services.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = RequestTimeout);
            },
        };
    }

    /// <summary>The integrations' request timeout. Read when the app is first used, so a test may change it before then.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(2);

    public FakePlex Fake { get; } = new();

    public HomePortFactory Factory { get; }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// The Plex item on for <paramref name="groupId"/>, with all three blocks on for group User, a URL, the token and
    /// the machine id; <paramref name="configure"/> changes the settings before they're saved.
    /// </summary>
    public async Task SetUpAsync(Action<PlexSettings>? configure = null, bool enabled = true, int groupId = GroupLevels.User, bool token = true, bool machineId = true)
    {
        await Factory.UpdateAsync(async db =>
        {
            db.HomepageItems.RemoveRange(db.HomepageItems);
            db.HomepageItems.Add(new HomepageItem { Type = "plex", Enabled = enabled, Order = 1, RequiredGroupId = groupId });
            if (!db.Tabs.Any())
            {
                db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            }

            await db.SaveChangesAsync(Cancel);
            var settings = new PlexSettings
            {
                Url = "http://plex.test:32400",
                Streams = true,
                StreamsGroupId = GroupLevels.User,
                StreamsExclude = "9",
                Recent = true,
                RecentGroupId = GroupLevels.User,
                RecentExclude = "7",
                Playlist = true,
                PlaylistGroupId = GroupLevels.User,
            };
            configure?.Invoke(settings);
            await new SettingsStore(db, TimeProvider.System).SaveAsync(PlexSettings.Section, settings, Cancel);
        });

        await using var scope = Factory.Services.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<SecretStore>();
        await secrets.ApplyAsync(PlexSettings.TokenSecret, token ? FakePlex.Token : string.Empty, Cancel);
        await secrets.ApplyAsync(PlexSettings.MachineIdSecret, machineId ? FakePlex.MachineId : string.Empty, Cancel);
    }

    public async Task<HttpClient> ClientAsync(string name, int groupId) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync(name, groupId));

    public void Dispose()
    {
        Factory.Dispose();
        Fake.Dispose();
    }
}
