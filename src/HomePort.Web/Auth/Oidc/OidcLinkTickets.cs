using System.Buffers.Text;
using System.Security.Cryptography;
using HomePort.Data;
using HomePort.Web.Admin;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Linking an identity to an Admin's or Co-Admin's account is confirmed first: that identity's second step can later
/// stand in for their HomePort code, so whoever holds the session could otherwise link one of their own. The page checks
/// the confirmation and gets a ticket for this session and provider, which the link URL carries; it works once, for five
/// minutes. Someone with nothing to confirm with yet (no code, no single sign-on that could count) may link without one;
/// either way it's recorded and raises a security alert.
/// </summary>
internal static class OidcLinkTickets
{
    public const string AuditAction = "oidc.link-start";

    public const string Parameter = "ticket";

    private const string ConfirmPurpose = "link-code";

    private static readonly TimeSpan Life = TimeSpan.FromMinutes(5);

    // Used flips once, so two requests racing on one ticket can't both get through.
    private sealed record Ticket(string SessionId, string Provider)
    {
        private int _used;

        public bool TryUse() => Interlocked.Exchange(ref _used, 1) == 0;
    }

    /// <summary>The link URL to go to, or why not.</summary>
    public static async Task<(string? Url, string? Refused)> StartAsync(
        IServiceScopeFactory scopes, CurrentUser caller, string providerId, string? code, string returnPath, CancellationToken cancellationToken)
    {
        var url = QueryHelpers.AddQueryString($"/oidc/{providerId}/link", "rd", returnPath);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        if (!await NeededAsync(services, caller, cancellationToken))
        {
            return (url, null);
        }

        if (caller.SessionId is null)
        {
            return (null, OidcAdminActions.NotAllowed);
        }

        var call = AdminCall.ForPage(services, caller);
        var status = await StepUp.StatusAsync(services, caller, cancellationToken);
        if ((status.HasCode || status.CanConfirm.Count > 0) &&
            await FreshCode.RequireAsync(call, code, ConfirmPurpose, cancellationToken) is { } refused)
        {
            return (null, refused.Message);
        }

        var ticket = Issue(services.GetRequiredService<IMemoryCache>(), caller.SessionId, providerId);
        AdminAudit.Add(call, AuditAction, providerId);
        await call.Db.SaveChangesAsync(cancellationToken);
        return (QueryHelpers.AddQueryString(url, Parameter, ticket), null);
    }

    /// <summary>Whether this caller's link needs a ticket: an Admin or Co-Admin while sensitive actions ask for a second factor.</summary>
    public static async Task<bool> NeededAsync(IServiceProvider services, CurrentUser caller, CancellationToken cancellationToken) =>
        GroupLevels.Allows(caller.GroupId, GroupLevels.CoAdmin) && (await StepUp.SettingsAsync(services, cancellationToken)).Required;

    /// <summary>A new ticket for this session and provider.</summary>
    internal static string Issue(IMemoryCache cache, string sessionId, string providerId)
    {
        var ticket = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        cache.Set(Key(ticket), new Ticket(sessionId, providerId), Life);
        return ticket;
    }

    /// <summary>Whether <paramref name="ticket"/> was made for this session and provider and hasn't been used.</summary>
    public static bool Matches(IMemoryCache cache, string? ticket, string? sessionId, string providerId) =>
        Find(cache, ticket, sessionId, providerId) is not null;

    /// <summary>
    /// Uses up <paramref name="ticket"/>; true when it was made for this session and provider, for one caller only. The
    /// link takes it once the redirect to the provider is ready, so a provider that's briefly down doesn't cost it.
    /// </summary>
    public static bool Take(IMemoryCache cache, string? ticket, string? sessionId, string providerId)
    {
        if (Find(cache, ticket, sessionId, providerId) is not { } found || !found.TryUse())
        {
            return false;
        }

        cache.Remove(Key(ticket!));
        return true;
    }

    private static Ticket? Find(IMemoryCache cache, string? ticket, string? sessionId, string providerId) =>
        !string.IsNullOrEmpty(ticket) && sessionId is not null && cache.TryGetValue(Key(ticket), out Ticket? found) &&
        found!.SessionId == sessionId && found.Provider == providerId
            ? found
            : null;

    private static string Key(string ticket) => "oidc-link-ticket:" + ticket;
}
