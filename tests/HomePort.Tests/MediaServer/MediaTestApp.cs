using HomePort.Data;
using HomePort.Integrations;
using HomePort.Integrations.Emby;
using HomePort.Integrations.Jellyfin;
using HomePort.Integrations.MediaServer;
using HomePort.Integrations.Plex;
using HomePort.Web.Sso.Jellyfin;
using Microsoft.Extensions.DependencyInjection;

namespace HomePort.Tests.MediaServer;

/// <summary>
/// HomePort with the Jellyfin or Emby widget pointed at a <see cref="FakeMediaServer"/>. Jellyfin is reached with the
/// single sign-on settings at a sub-path (<c>/jellyfin</c>), as Organizr shares <c>jellyfinURL</c> and <c>jellyfinToken</c>.
/// </summary>
internal sealed class MediaTestApp : IDisposable
{
    public const string JellyfinUrl = "http://jellyfin.test:8096/jellyfin";
    public const string JellyfinPublicUrl = "https://watch.example.test";
    public const string EmbyUrl = "http://emby.test:8096";

    public MediaTestApp(string type, Action<IServiceCollection>? services = null)
    {
        Type = type;
        Fake = new FakeMediaServer(type, type == "jellyfin" ? "/jellyfin" : string.Empty);
        Factory = new HomePortFactory
        {
            TestServices = collection =>
            {
                foreach (var tls in Enum.GetValues<IntegrationTls>())
                {
                    collection.AddHttpClient(IntegrationHttp.ClientName(type, tls)).ConfigurePrimaryHttpMessageHandler(() => Fake);
                }

                collection.Configure<IntegrationHttpOptions>(options => options.RequestTimeout = RequestTimeout);
                services?.Invoke(collection);
            },
        };
    }

    /// <summary>
    /// The integrations' request timeout, read when the app is first used. Far beyond what a busy machine needs for the
    /// fake's instant answers; a stalled-answer test sets a short one, as only the timeout can end its read.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(2);

    public string Type { get; }

    /// <summary>Jellyfin or Emby, as titles and Organizr's keys spell it.</summary>
    public string Title => Type == "jellyfin" ? "Jellyfin" : "Emby";

    public FakeMediaServer Fake { get; }

    public HomePortFactory Factory { get; }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>
    /// The widget on for <paramref name="groupId"/>, both blocks on for group User, showing what "kid" sees, with a URL
    /// and the key; <paramref name="configure"/> changes the widget's settings and <paramref name="shared"/> the ones
    /// shared with Plex before they're saved.
    /// </summary>
    public async Task SetUpAsync(
        Action<MediaServerWidgetSettings>? configure = null, bool enabled = true, int groupId = GroupLevels.User, bool key = true, bool url = true,
        Action<PlexSettings>? shared = null)
    {
        await Factory.UpdateAsync(async db =>
        {
            db.HomepageItems.RemoveRange(db.HomepageItems);
            db.HomepageItems.Add(new HomepageItem { Type = Type, Enabled = enabled, Order = 1, RequiredGroupId = groupId });
            if (!db.Tabs.Any())
            {
                db.Tabs.Add(new Tab { Name = "Homepage", Type = TabType.Internal, Url = "api/v2/page/homepage", Enabled = true, IsDefault = true, GroupId = GroupLevels.Guest });
            }

            await db.SaveChangesAsync(Cancel);
            var store = new SettingsStore(db, TimeProvider.System);
            MediaServerWidgetSettings settings = Type == "jellyfin" ? new JellyfinHomepageSettings() : new EmbySettings { Url = url ? EmbyUrl : string.Empty };
            settings.Streams = true;
            settings.StreamsGroupId = GroupLevels.User;
            settings.Recent = true;
            settings.RecentGroupId = GroupLevels.User;
            settings.LibraryUser = "kid";
            configure?.Invoke(settings);
            if (settings is EmbySettings emby)
            {
                await store.SaveAsync(EmbySettings.Section, emby, Cancel);
            }
            else
            {
                await store.SaveAsync(JellyfinHomepageSettings.Section, (JellyfinHomepageSettings)settings, Cancel);
                await store.SaveAsync(JellyfinSsoSettings.Section, new JellyfinSsoSettings { Url = url ? JellyfinUrl : string.Empty, PublicUrl = JellyfinPublicUrl }, Cancel);
            }

            var plex = new PlexSettings();
            shared?.Invoke(plex);
            await store.SaveAsync(PlexSettings.Section, plex, Cancel);
        });

        await SetKeyAsync(key ? FakeMediaServer.ApiKey : string.Empty);
    }

    public string KeySecret => Type == "jellyfin" ? JellyfinSsoSettings.ApiKeySecret : EmbySettings.ApiKeySecret;

    public async Task SetKeyAsync(string key)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SecretStore>().ApplyAsync(KeySecret, key, Cancel);
    }

    public async Task<HttpClient> ClientAsync(string name, int groupId) =>
        await Factory.SignedInClientAsync(await Factory.AddUserAsync($"{Type}-{name}", groupId));

    public void Dispose()
    {
        Factory.Dispose();
        Fake.Dispose();
    }
}
