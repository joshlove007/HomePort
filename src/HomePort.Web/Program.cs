using System.Globalization;
using HomePort.Data;
using HomePort.Web.Address;
using HomePort.Web.Admin;
using HomePort.Web.Admin.Audit;
using HomePort.Web.AdminApi;
using HomePort.Web.Announcements;
using HomePort.Web.ApiTokens;
using HomePort.Web.Auth;
using HomePort.Web.Auth.DirectoryGroups;
using HomePort.Web.Auth.Oidc;
using HomePort.Web.Auth.ShipDirectory;
using HomePort.Web.Backups;
using HomePort.Web.Certificates;
using HomePort.Web.Compat;
using HomePort.Web.Connect;
using HomePort.Web.Dock;
using HomePort.Web.Components;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;
using HomePort.Web.Health;
using HomePort.Web.Homepage;
using HomePort.Web.Hosting;
using HomePort.Web.Https;
using HomePort.Web.Import;
using HomePort.Web.Mail;
using HomePort.Web.Mcp;
using HomePort.Web.Plugins;
using HomePort.Web.Plugins.Speedtest;
using HomePort.Web.Pwa;
using HomePort.Web.SecurityAlerts;
using HomePort.Web.SelfService;
using HomePort.Web.Sso;
using HomePort.Web.Sso.Plex;
using HomePort.Web.Tabs;
using HomePort.Web.Users;
using HomePort.Web.Users.Avatars;
using HomePort.Web.Users.Identity;

// The runtime image has no shell or curl, so Docker's HEALTHCHECK runs the app itself in probe mode.
if (args is ["--healthcheck", ..])
{
    return await HealthProbe.RunAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:8080/healthz");
}

if (args is ["--check-text"])
{
    return TextCheck.Run(Console.Out);
}

// Numbers, dates and sorting are the same wherever HomePort runs: the server's own language settings don't count.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

if (await ImportCli.TryRunAsync(args) is { } importExitCode)
{
    return importExitCode;
}

if (await AdminCli.TryRunAsync(args) is { } adminExitCode)
{
    return adminExitCode;
}

var builder = WebApplication.CreateBuilder(args);

// One line per feature: each feature folder has a <Feature>Setup (services, middleware) and/or <Feature>Endpoints (routes).
var options = builder.AddHomePortHosting();
builder.AddHomePortData(options.ResolvedDataPath, options.SecretFileFolder);
builder.AddHomePortAuth(options);
builder.AddHomePortSignin();
builder.AddHomePortMail();
builder.AddHomePortSelfService();
builder.AddHomePortOidc();
builder.AddHomePortAvatars();
builder.AddHomePortIdentity();
builder.AddHomePortForwardAuth();
builder.AddHomePortGate();
builder.AddHomePortCertificates();
builder.AddHomePortHttps();
builder.AddHomePortSessionConsole();
builder.AddHomePortSso();
builder.AddHomePortPlexSso();
builder.AddHomePortUi();
builder.AddHomePortTabs();
builder.AddHomePortDock();
builder.AddHomePortConnect();
builder.AddHomePortAudit();
builder.AddHomepage(options);
builder.AddHomePortPlugins();
builder.AddHomePortSecurityAlerts();
builder.AddHomePortHealth();
builder.AddHomePortApiTokens();
builder.AddHomePortAdminApi();
builder.AddHomePortBackups();
builder.AddHomePortAddress();

var app = builder.Build();

// Before anything opens the database: a restore staged on the admin page swaps it in here.
await app.ApplyPendingRestoreAsync();
await app.MigrateHomePortDataAsync();
// Before the first request: the address settings saved on the admin page, over the Compose values.
await AddressSettings.LoadAsync(app.Services, options, CancellationToken.None);
await app.Services.GetRequiredService<EdgeListeners>().LoadAsync(CancellationToken.None);
// While the audit entries that show where old password hashes came from are still there (auth-and-sso.md §9 item 20).
await HomePort.Web.Auth.DirectoryPasswordCopy.RecordAllAsync(app.Services, CancellationToken.None);
await HomePort.Web.Auth.Oidc.OidcConnection.StartAsync(app.Services, CancellationToken.None);

app.UseQuickStop();
UnreadableHosts.Use(app);
app.UseEdgeRequests();
app.UseHomePortHosting(options);
app.UseVisitorLog();
app.UseGate();
app.UseForwardAuth();
app.UseHomePortAdminApi();
app.UseAddressChanges();
app.UsePageConnectionOrigin();
app.UseAuthentication();
app.UseShipConnect();
app.UseShipActivity();
app.UseOidcRecheck();
app.UseHomePortSso();
app.UsePlexSso();
app.UseHomePortAdminApiLimits();
app.UseAuthorization();
app.UseAntiforgery();

app.MapHomePortHealth();
app.MapCompatEndpoints();
app.MapAdminApiEndpoints();
app.MapHomePortMcp();
app.MapOidcEndpoints();
app.MapDirectoryGroupEndpoints();
app.MapDockChanged();
app.MapShipActivity();
app.MapShipConnect();
HomePort.Web.Components.Portal.PeopleSearch.Map(app);
HomePort.Web.Components.Portal.SettingsSearch.Map(app);
HomePort.Web.Dock.DockKnown.Map(app);
app.MapPlexSsoEndpoints();
app.MapSignOutEndpoints();
app.MapSigninBackgroundEndpoints();
app.MapTwoFactorResetEndpoint();
app.MapTabsEndpoints();
app.MapAuditEndpoints();
app.MapAvatarEndpoints();
app.MapForwardAuthEndpoints();
app.MapGateEndpoints();
app.MapSpeedtestEndpoints();
app.MapPluginEndpoints();
app.MapBackupEndpoints();
app.MapAddressEndpoints();
app.MapHomepageEndpoints();
app.MapAnnouncementEndpoints();
app.MapPwaEndpoints();
app.MapHomePortUi();

await app.RunAsync();
return 0;

// Lets WebApplicationFactory<Program> find the entry point in tests.
public partial class Program;
