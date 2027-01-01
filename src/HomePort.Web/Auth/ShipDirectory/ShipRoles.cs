using System.Collections.Concurrent;
using System.Text.Json;
using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth.Oidc;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>Who SHIP called one of its admins, as saved in the settings section <see cref="Section"/>.</summary>
internal sealed class ShipRoleSettings
{
    public const string Section = "shipDirectoryRoles";

    /// <summary>The SHIP that said so. Another one's answers don't count.</summary>
    public string? Issuer { get; set; }

    /// <summary>By account id. Nobody is in it before they signed in with SHIP.</summary>
    public Dictionary<int, bool> Admins { get; set; } = [];
}

/// <summary>
/// What somebody gets to see of SHIP on HomePort's admin pages. <see cref="KnownAdmin"/> is null when SHIP hasn't said yet.
/// </summary>
internal sealed record ShipAccess(bool? KnownAdmin, bool SeesDirectory)
{
    public static readonly ShipAccess None = new(null, false);

    /// <summary>SHIP's buttons, and with them what makes HomePort read SHIP before that's due.</summary>
    public bool SeesButtons => SeesDirectory && KnownAdmin == true;
}

/// <summary>
/// Remembers who SHIP called one of its admins (<c>ship_roles</c>) at their latest sign-in while HomePort follows it, and
/// says what that lets them see. It never allows a change: SHIP checks everybody itself.
/// </summary>
internal sealed partial class ShipRoles(IServiceScopeFactory scopes, ILogger<ShipRoles> logger)
{
    // What SHIP said last couldn't be saved for these, so what is saved for them may be wrong.
    private readonly ConcurrentDictionary<int, bool> _unsaved = new();

    /// <summary>
    /// SHIP's people without a HomePort account and its groups with their members are for Admins, and for a Co-Admin whom
    /// the SHIP that HomePort follows calls an admin. The level is the one in the database now, not the page's.
    /// </summary>
    public async Task<ShipAccess> AccessAsync(HomePortDb db, int? userId, CancellationToken cancellationToken)
    {
        if (userId is not { } id || await ShipMode.AddressAsync(db, cancellationToken) is not { } issuer ||
            await db.Users.Where(u => u.Id == id && !u.Disabled).Select(u => (int?)u.GroupId).FirstOrDefaultAsync(cancellationToken) is not { } level ||
            !GroupLevels.Allows(level, GroupLevels.CoAdmin))
        {
            return ShipAccess.None;
        }

        var saved = await LoadAsync(db, cancellationToken);
        bool? admin = saved.Issuer == issuer && !_unsaved.ContainsKey(id) && saved.Admins.TryGetValue(id, out var said) ? said : null;
        return new ShipAccess(admin, GroupLevels.Allows(level, GroupLevels.Admin) || admin == true);
    }

    /// <summary>
    /// Keeps what <paramref name="issuer"/>, the SHIP that HomePort follows, says about somebody in <paramref name="claims"/>.
    /// In a database context of its own and without ever failing: it's no reason to refuse a sign-in. Nothing changes once
    /// <paramref name="providerId"/> no longer has the <paramref name="connection"/> that said it.
    /// </summary>
    public async Task RememberAsync(int userId, string providerId, string connection, string issuer, JsonElement claims, CancellationToken cancellationToken)
    {
        try
        {
            var admin = OidcIdentity.GroupValues(claims, "ship_roles").Contains("admin");
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            if (!IsSaved(await LoadAsync(db, cancellationToken), userId, issuer, admin))
            {
                var still = true;
                await AdminWrite.RunUpkeepAsync(db, async () =>
                {
                    if (!(still = await OidcConnection.IsStillAsync(db, providerId, connection, cancellationToken)))
                    {
                        return null;
                    }

                    var roles = await LoadAsync(db, cancellationToken);
                    if (roles.Issuer != issuer)
                    {
                        roles = new ShipRoleSettings { Issuer = issuer };
                    }

                    roles.Admins[userId] = admin;
                    // Accounts that are gone since.
                    var known = roles.Admins.Keys.ToList();
                    var left = await db.Users.Where(u => known.Contains(u.Id)).Select(u => u.Id).ToListAsync(cancellationToken);
                    roles.Admins = roles.Admins.Where(a => left.Contains(a.Key)).ToDictionary();
                    await new SettingsStore(db, TimeProvider.System).SaveAsync(ShipRoleSettings.Section, roles, cancellationToken);
                    return null;
                }, cancellationToken);
                if (!still)
                {
                    return;
                }
            }

            _unsaved.TryRemove(userId, out _);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _unsaved[userId] = true;
            LogNotSaved(logger, exception);
        }
    }

    private static bool IsSaved(ShipRoleSettings roles, int userId, string issuer, bool admin) =>
        roles.Issuer == issuer && roles.Admins.TryGetValue(userId, out var said) && said == admin;

    private static Task<ShipRoleSettings> LoadAsync(HomePortDb db, CancellationToken cancellationToken) =>
        new SettingsStore(db, TimeProvider.System).GetAsync<ShipRoleSettings>(ShipRoleSettings.Section, cancellationToken);

    [LoggerMessage(EventId = 789, Level = LogLevel.Warning, Message = "SHIP directory: couldn't save whether SHIP calls somebody an admin, so SHIP's buttons stay away until their next sign-in")]
    private static partial void LogNotSaved(ILogger logger, Exception exception);
}
