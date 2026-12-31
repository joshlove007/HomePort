using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Which providers somebody signed in with, or linked, since their settings and client secret were last saved. Only then
/// is a provider known to work: one with a wrong address or client ID can be turned on like any other. It goes by the
/// audit log, so it's forgotten when the entries are too old to keep.
/// </summary>
internal static class OidcTried
{
    public static async Task<IReadOnlySet<string>> ReadAsync(HomePortDb db, CancellationToken cancellationToken)
    {
        var tried = new HashSet<string>();
        foreach (var id in OidcPresets.All.Select(preset => preset.Id))
        {
            var (section, secret) = (OidcProviderSettings.SectionFor(id), OidcProviderSettings.SecretName(id));
            if (await db.Settings.Where(s => s.Name == section).Select(s => (DateTime?)s.Updated).FirstOrDefaultAsync(cancellationToken) is not { } saved)
            {
                continue;
            }

            if (await db.Secrets.Where(s => s.Name == secret).Select(s => (DateTime?)s.Updated).FirstOrDefaultAsync(cancellationToken) is { } newer && newer > saved)
            {
                saved = newer;
            }

            string signedIn = $"Signed in with {id}", linked = $"Linked {id}";
            if (await db.AuditLog.AnyAsync(entry => entry.Time >= saved &&
                    ((entry.Action == "signin.oidc" && entry.Detail == signedIn) || (entry.Action == "oidc.link" && entry.Detail == linked)), cancellationToken))
            {
                tried.Add(id);
            }
        }

        return tried;
    }
}
