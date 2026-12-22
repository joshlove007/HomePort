using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace HomePort.Parity;

/// <summary>compatibility.md §E #42-49 and 61: configuration, OIDC and the Jellyfin SSO plugin.</summary>
public sealed class ConfigAndSsoCases(ParityEnvironment env)
{
    private const string Masked = "***Secure***";

    [ParityFact]
    public async Task Case42_install_secret_is_masked()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/config/organizrHash") with { As = "admin" }, new() { SameValues = ["response.data"] });

        Assert.Equal(Masked, result.HomePort.Value("response.data"));
    }

    [ParityFact]
    public async Task Case43_password_settings_read_back_masked_in_homeport()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var save = ParityRequest.Put("/api/v2/config") with { WithApiKey = true, Json = """{"unifiPassword":"x"}""" };
        var read = ParityRequest.Get("/api/v2/config/unifiPassword") with { WithApiKey = true };

        await env.AssertSameAsync(save);
        var homePort = await env.HomePort.SendAsync(read, cancellationToken);
        var baseline = await ReadSettledAsync(env.Fork, read, cancellationToken);

        // Documented divergence: Organizr returns its ciphertext, HomePort the mask.
        ParityAssert.SkipIfMissing(homePort, read, baseline);
        ParityAssert.Same(read, baseline, homePort, new() { Divergences = [KnownDivergences.MaskedConfigSecrets] });
        Assert.Equal("x", Decrypt(baseline.Value("response.data")!, env.Install.OrganizrHash));
        Assert.Equal(Masked, homePort.Value("response.data"));
    }

    [ParityFact]
    public async Task Case44_empty_config_update_is_409()
    {
        var result = await env.AssertSameAsync(ParityRequest.Put("/api/v2/config") with { WithApiKey = true, Json = "{}" });

        Assert.Equal(409, result.HomePort.Status);
    }

    [ParityFact]
    public async Task Case45_no_oidc_providers_when_oidc_is_off()
    {
        var result = await env.AssertSameAsync(ParityRequest.Get("/api/v2/oidc/providers"), new() { SameValues = ["response.data"] });

        Assert.Empty(Assert.IsType<JsonArray>(result.HomePort.Node("response.data")));
    }

    [ParityFact(Skip = "Case 46 needs a throwaway OpenID provider in the harness and Entra settings on both sides.")]
    public void Case46_entra_authorize_redirects_with_pkce()
    {
    }

    [ParityFact(Skip = "Case 47 is a full browser sign-in against Entra; it needs a mock IdP plus Jellyfin and Seerr containers.")]
    public void Case47_full_entra_sign_in_sets_the_sso_cookies()
    {
    }

    [ParityFact(Skip = "Case 48 needs a throwaway OpenID provider in the harness.")]
    public void Case48_callback_replay_shows_the_already_used_page()
    {
    }

    [ParityFact(Skip = "Case 49 needs a Jellyfin container with the HomePort SSO plugin (formerly Organizr SSO) and a browser.")]
    public void Case49_jellyfin_follows_portal_sign_in_and_out()
    {
    }

    [ParityFact(Skip = "Case 61 needs a throwaway Jellyfin container configured on both sides.")]
    public void Case61_jellyfin_plugin_status()
    {
    }

    /// <summary>Organizr serves its config file through PHP's code cache, which notices a save only after a couple of seconds.</summary>
    private static async Task<ResponseSnapshot> ReadSettledAsync(ParityTarget target, ParityRequest read, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var snapshot = await target.SendAsync(read, cancellationToken);
            if (!string.IsNullOrEmpty(snapshot.Value("response.data")) || attempt == 20)
            {
                return snapshot;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
        }
    }

    /// <summary>data-model.md §3: AES-256-CBC, key and IV derived from organizrHash, Base64 ciphertext.</summary>
    private static string Decrypt(string base64, string organizrHash)
    {
        var hash = Encoding.UTF8.GetBytes(organizrHash);
        var key = new byte[32];
        hash.AsSpan(0, Math.Min(32, hash.Length)).CopyTo(key);
        var iv = hash.Length >= 16
            ? hash[..16]
            : [.. hash, .. Encoding.ASCII.GetBytes("0123456789abcdefghijklmnopqrstuvwxyz!@#$%^&*")[..(16 - hash.Length)]];

        using var aes = Aes.Create();
        aes.Key = key;
        return Encoding.UTF8.GetString(aes.DecryptCbc(Convert.FromBase64String(base64), iv));
    }
}
