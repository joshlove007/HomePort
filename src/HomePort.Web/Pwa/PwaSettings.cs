using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;

namespace HomePort.Web.Pwa;

/// <summary>
/// Settings section <c>pwa</c> (the "Installable app" card on Admin > Portal > Portal settings, Admins only): whether pages link the web app manifest and run the
/// service worker. On by default; off unregisters the worker in every browser that has it.
/// </summary>
internal sealed class PwaSettings
{
    public const string Section = "pwa";
    public const string AdminOnly = "Only admins can change the installable app.";

    public bool Enabled { get; set; } = true;

    /// <summary>The saved settings; a section that can't be read counts as on, the default.</summary>
    public static async Task<PwaSettings> ReadAsync(SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<PwaSettings>(Section, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return new PwaSettings();
        }
    }

    /// <summary>Turns the installable app on or off (Admins only, audited).</summary>
    public static async Task<AdminError?> SaveAsync(IServiceProvider services, CurrentUser caller, TimeProvider time, bool enabled)
    {
        if (caller is not { Id: not null, GroupId: GroupLevels.Admin })
        {
            return new AdminError(StatusCodes.Status403Forbidden, AdminOnly);
        }

        var store = services.GetRequiredService<SettingsStore>();
        var before = await ReadAsync(store, CancellationToken.None);
        if (before.Enabled != enabled)
        {
            AdminAudit.Add(services.GetRequiredService<HomePortDb>(), caller, time, "config.update",
                $"Installable app: enabled ({(before.Enabled ? "on" : "off")} -> {(enabled ? "on" : "off")})");
        }

        await store.SaveAsync(Section, new PwaSettings { Enabled = enabled });
        return null;
    }
}
