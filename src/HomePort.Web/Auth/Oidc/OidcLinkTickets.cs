using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;

namespace HomePort.Web.Auth.Oidc;

/// <summary>
/// Linking a sign-in, from the account page and back: a ticket made once the person confirmed it's them
/// (<see cref="SignInProof"/>), which goes to the provider (<see cref="Take"/>), comes back with who signed in there
/// (<see cref="Answer"/>) and is saved after a last click (<see cref="Finish"/>). Each step works once and in that order,
/// only for the session that started it. The caller also checks that the account's security stamp is still the one it was
/// confirmed under, so a password change or "sign out everywhere" in between ends it.
/// </summary>
internal static class OidcLinkTickets
{
    public const string Parameter = "ticket";

    // Longer than a sign-in at the provider may take (OidcPending.Lifetime), with time to read the last page.
    private static readonly TimeSpan Life = TimeSpan.FromMinutes(15);

    internal enum Step
    {
        Ready,
        AtProvider,
        Answered,
        Done,
    }

    internal sealed class Ticket(string sessionId, string stamp, string provider, string? from)
    {
        private int _step = (int)Step.Ready;

        public string SessionId => sessionId;

        public string Stamp => stamp;

        public string Provider => provider;

        /// <summary>The admin page to go back to (<see cref="AccountLinkEndpoints.AdminPageOf"/>).</summary>
        public string? From => from;

        /// <summary>Who signed in at the provider, once it answered.</summary>
        public OidcIdentity? Identity { get; internal set; }

        /// <summary>The provider's connection that answered (<see cref="OidcConnection.IdOf"/>).</summary>
        public string? Connection { get; internal set; }

        // Two requests racing on one ticket can't both get through.
        internal bool Move(Step from, Step to) => Interlocked.CompareExchange(ref _step, (int)to, (int)from) == (int)from;

        internal bool Is(Step step) => Volatile.Read(ref _step) == (int)step;
    }

    /// <summary>A new ticket for this session and provider.</summary>
    public static string Issue(IMemoryCache cache, string sessionId, string stamp, string providerId, string? from = null)
    {
        var ticket = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        cache.Set(Key(ticket), new Ticket(sessionId, stamp, providerId, from), Life);
        return ticket;
    }

    /// <summary>Goes to the provider with <paramref name="ticket"/>; true when it was made for this session and provider, for one caller only.</summary>
    public static bool Take(IMemoryCache cache, string? ticket, string? sessionId, string providerId) =>
        Find(cache, ticket, sessionId) is { } found && found.Provider == providerId && found.Move(Step.Ready, Step.AtProvider);

    /// <summary>Makes a taken ticket usable again: the provider couldn't be reached, so the person tries again without confirming again.</summary>
    public static void GiveBack(IMemoryCache cache, string? ticket, string? sessionId) =>
        Find(cache, ticket, sessionId)?.Move(Step.AtProvider, Step.Ready);

    /// <summary>The ticket whose sign-in at the provider this session is waiting for, or null.</summary>
    public static Ticket? AtProvider(IMemoryCache cache, string? ticket, string? sessionId, string providerId) =>
        Find(cache, ticket, sessionId) is { } found && found.Provider == providerId && found.Is(Step.AtProvider) ? found : null;

    /// <summary>The provider answered: <paramref name="identity"/> waits for the last click. False when it did already.</summary>
    public static bool Answer(Ticket ticket, OidcIdentity identity, string? connection = null)
    {
        ticket.Connection ??= connection;
        ticket.Identity ??= identity;
        return ticket.Move(Step.AtProvider, Step.Answered);
    }

    /// <summary>The answered ticket, to show what would be linked.</summary>
    public static Ticket? Answered(IMemoryCache cache, string? ticket, string? sessionId) =>
        Find(cache, ticket, sessionId) is { } found && found.Is(Step.Answered) ? found : null;

    /// <summary>Uses up the answered ticket to save its link, for one caller only.</summary>
    public static Ticket? Finish(IMemoryCache cache, string? ticket, string? sessionId) =>
        Find(cache, ticket, sessionId) is { } found && found.Move(Step.Answered, Step.Done) ? found : null;

    private static Ticket? Find(IMemoryCache cache, string? ticket, string? sessionId) =>
        !string.IsNullOrEmpty(ticket) && sessionId is not null && cache.TryGetValue(Key(ticket), out Ticket? found) && found!.SessionId == sessionId ? found : null;

    private static string Key(string ticket) => "oidc-link-ticket:" + ticket;
}
