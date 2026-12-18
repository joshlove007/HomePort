using HomePort.Data;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

public sealed class SignInHooksTests
{
    private static readonly User Someone = new() { Id = 42, Username = "someone" };

    [Fact]
    public async Task Signed_in_hooks_run_in_order_and_a_failing_one_does_not_stop_the_next()
    {
        var (http, logs) = NewContext();
        var hooks = new SignInHooks();
        var ran = new List<string>();
        hooks.OnSignedIn((_, _) => { ran.Add("first"); return Task.CompletedTask; });
        hooks.OnSignedIn((_, _) => throw new InvalidOperationException("Jellyfin is down"));
        hooks.OnSignedIn((e, _) => { ran.Add($"third:{e.Method}"); return Task.CompletedTask; });

        await hooks.RunSignedInAsync(new SignInEvent(http, Someone, "ldap", "hunter2-password", new Dictionary<string, string>()), TestContext.Current.CancellationToken);

        Assert.Equal(["first", "third:ldap"], ran);
        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("signed-in", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Signing_out_hooks_keep_going_after_a_failure()
    {
        var (http, _) = NewContext();
        var hooks = new SignInHooks();
        var ran = new List<string>();
        hooks.OnSigningOut((_, _, _) => throw new InvalidOperationException("boom"));
        hooks.OnSigningOut((_, user, _) => { ran.Add(user?.Username ?? "guest"); return Task.CompletedTask; });

        await hooks.RunSigningOutAsync(http, Someone, TestContext.Current.CancellationToken);

        Assert.Equal(["someone"], ran);
    }

    [Fact]
    public async Task Buttons_are_ordered_by_order_then_label_and_a_failing_provider_is_skipped()
    {
        var (http, _) = NewContext();
        var hooks = new SignInHooks();
        hooks.AddButtons((_, _) => Task.FromResult<IEnumerable<SignInButton>>([new("plex", "Sign in with Plex", "/signin/plex", 50), new("seerr", "Seerr", "/signin/seerr")]));
        hooks.AddButtons((_, _) => throw new InvalidOperationException("provider broke"));
        hooks.AddButtons((_, _) => Task.FromResult<IEnumerable<SignInButton>>([new("entra", "Sign in with Microsoft", "/signin/entra", 10), new("authelia", "Authelia", "/signin/authelia")]));

        var buttons = await hooks.GetButtonsAsync(http, TestContext.Current.CancellationToken);

        Assert.Equal(["entra", "plex", "authelia", "seerr"], buttons.Select(b => b.Key));
    }

    [Fact]
    public void The_event_never_prints_the_password_or_tokens()
    {
        var signIn = new SignInEvent(new DefaultHttpContext(), Someone, "oidc:entra", "hunter2-password", new Dictionary<string, string> { ["graph"] = "token-abc" });

        Assert.DoesNotContain("hunter2", signIn.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("token-abc", signIn.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ending_a_session_runs_the_signing_out_hooks_then_revokes_it()
    {
        using var factory = new HomePortFactory();
        var user = await factory.AddUserAsync("leaving", GroupLevels.User);
        var seen = new List<string>();
        var revokedWhenHookRan = true;
        factory.Services.GetRequiredService<SignInHooks>().OnSigningOut(async (http, signedOut, ct) =>
        {
            seen.Add(signedOut?.Username ?? "none");
            var db = http.RequestServices.GetRequiredService<HomePortDb>();
            revokedWhenHookRan = await db.Sessions.AnyAsync(s => s.UserId == user.Id && s.Revoked, ct);
        });
        using var client = await factory.SignedInClientAsync(user);

        using var response = await client.GetAsync(new Uri("/test/signout", UriKind.Relative), TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
        Assert.Equal(["leaving"], seen);
        Assert.False(revokedWhenHookRan);
        await factory.UpdateAsync(async db => Assert.True(await db.Sessions.AllAsync(s => s.UserId != user.Id || s.Revoked, TestContext.Current.CancellationToken)));
    }

    private static (DefaultHttpContext Http, ListLoggerProvider Logs) NewContext()
    {
        var logs = new ListLoggerProvider();
        var services = new ServiceCollection().AddLogging(logging => logging.AddProvider(logs)).BuildServiceProvider();
        return (new DefaultHttpContext { RequestServices = services }, logs);
    }
}
