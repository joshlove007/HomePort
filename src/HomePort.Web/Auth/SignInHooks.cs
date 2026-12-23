using HomePort.Data;

namespace HomePort.Web.Auth;

/// <summary>A button on the sign-in page, for example "Sign in with Microsoft".</summary>
public sealed record SignInButton(string Key, string Label, string StartUrl, int Order = 100)
{
    /// <summary>A logo to show instead of the one the key stands for.</summary>
    public string? Logo { get; init; }
}

/// <summary>
/// A finished sign-in. <see cref="Method"/> is <c>local</c>, <c>ldap</c>, <c>oidc:entra</c> and so on.
/// <see cref="Password"/> is only set for password sign-ins (for SSO into apps that need it): never store or log it.
/// <see cref="ProviderTokens"/> holds tokens the identity provider returned, for example an Entra access token for Graph.
/// </summary>
public sealed record SignInEvent(HttpContext Http, User User, string Method, string? Password, IReadOnlyDictionary<string, string> ProviderTokens)
{
    // The generated ToString would print the password and tokens.
    public override string ToString() => $"SignInEvent {{ User = {User.Username}, Method = {Method} }}";
}

/// <summary>
/// Lets features join in on sign-in without editing each other's files: sign-in buttons (OIDC providers), work after
/// a sign-in (SSO cookies for Jellyfin/Seerr/Plex, avatar sync, the compat cookie) and before a sign-out (clearing
/// them). Register from your own <c>&lt;Feature&gt;Setup</c> with <c>builder.SignInHooks()</c>. A hook that throws is
/// logged and skipped; the sign-in or sign-out and the other hooks carry on.
/// </summary>
public sealed partial class SignInHooks
{
    private readonly List<Func<HttpContext, CancellationToken, Task<IEnumerable<SignInButton>>>> _buttons = [];
    private readonly List<Func<SignInEvent, CancellationToken, Task>> _signedIn = [];
    private readonly List<Func<HttpContext, User?, CancellationToken, Task>> _signingOut = [];

    // Hooks are registered while the app starts, before any request, so plain lists are enough.
    public void AddButtons(Func<HttpContext, CancellationToken, Task<IEnumerable<SignInButton>>> provider) => _buttons.Add(provider);

    public void OnSignedIn(Func<SignInEvent, CancellationToken, Task> hook) => _signedIn.Add(hook);

    public void OnSigningOut(Func<HttpContext, User?, CancellationToken, Task> hook) => _signingOut.Add(hook);

    /// <summary>Every provider's buttons, ordered by <see cref="SignInButton.Order"/> then label.</summary>
    public async Task<IReadOnlyList<SignInButton>> GetButtonsAsync(HttpContext http, CancellationToken cancellationToken)
    {
        var buttons = new List<SignInButton>();
        foreach (var provider in _buttons)
        {
            try
            {
                buttons.AddRange(await provider(http, cancellationToken));
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogHookFailed(LoggerFor(http), exception, "sign-in buttons", Describe(provider));
            }
        }

        return [.. buttons.OrderBy(b => b.Order).ThenBy(b => b.Label, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Runs the signed-in hooks in registration order. Sign-in flows call this right after <see cref="Sessions.StartAsync"/>.</summary>
    public async Task RunSignedInAsync(SignInEvent signIn, CancellationToken cancellationToken)
    {
        foreach (var hook in _signedIn)
        {
            try
            {
                await hook(signIn, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogHookFailed(LoggerFor(signIn.Http), exception, $"signed-in ({signIn.Method}, user {signIn.User.Id})", Describe(hook));
            }
        }
    }

    /// <summary>Runs the signing-out hooks in registration order. <see cref="Sessions.EndAsync"/> calls this before revoking the session.</summary>
    public async Task RunSigningOutAsync(HttpContext http, User? user, CancellationToken cancellationToken)
    {
        foreach (var hook in _signingOut)
        {
            try
            {
                await hook(http, user, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogHookFailed(LoggerFor(http), exception, $"signing-out (user {user?.Id})", Describe(hook));
            }
        }
    }

    private static ILogger LoggerFor(HttpContext http) =>
        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger<SignInHooks>();

    private static string Describe(Delegate hook) => hook.Method.DeclaringType?.FullName ?? hook.Method.Name;

    // Only the hook's name and the exception; hooks must keep secrets out of their exception messages.
    [LoggerMessage(EventId = 300, Level = LogLevel.Error, Message = "A {Stage} hook from {Hook} failed; carrying on without it")]
    private static partial void LogHookFailed(ILogger logger, Exception exception, string stage, string hook);
}
