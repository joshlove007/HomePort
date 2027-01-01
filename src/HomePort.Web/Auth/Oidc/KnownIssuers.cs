using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Who each provider last said it is, for as long as its address, tenant and client stay the same. With that, somebody's link is
/// still recognised while the provider can't be reached (<see cref="StepUp"/>), also after a save that changed none of them.
/// </summary>
internal static class KnownIssuers
{
    // Not under "oidc.": nobody sets this, and the config API has no key for it.
    private static string Section(OidcPreset preset) => "known-issuer." + preset.Id;

    internal sealed class Known : ReadableWhenDamaged
    {
        public string? Address { get; set; }

        public string? ClientId { get; set; }

        public string? Issuer { get; set; }
    }

    /// <summary>The issuer, or null when this address and client haven't answered yet, or what was kept can't be read.</summary>
    public static async Task<string?> FindAsync(IServiceProvider services, OidcPreset preset, OidcProviderSettings provider, CancellationToken cancellationToken)
    {
        var known = await services.GetRequiredService<SettingsStore>().GetAsync<Known>(Section(preset), cancellationToken);
        return known.Issuer is { Length: > 0 } issuer && known.Address == preset.DiscoveryUrlFor(provider) && known.ClientId == provider.ClientId?.Trim() ? issuer : null;
    }

    /// <summary>Keeps it when it's news. Not inside a write transaction: this has a context of its own, which would wait for that one.</summary>
    public static async Task RememberAsync(
        IServiceProvider services, HomePortDb db, OidcPreset preset, OidcProviderSettings provider, string? issuer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(issuer) || db.Database.CurrentTransaction is not null || await FindAsync(services, preset, provider, cancellationToken) == issuer)
        {
            return;
        }

        try
        {
            await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<SettingsStore>().SaveAsync(Section(preset),
                new Known { Address = preset.DiscoveryUrlFor(provider), ClientId = provider.ClientId?.Trim(), Issuer = issuer }, cancellationToken);
        }
        catch (Exception exception) when (exception is DbUpdateException or System.Data.Common.DbException)
        {
            // Two at once, or the database is busy: the next one keeps it.
        }
    }
}
