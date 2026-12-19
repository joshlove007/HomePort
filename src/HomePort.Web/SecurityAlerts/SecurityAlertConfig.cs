using HomePort.Data;
using HomePort.Web.Homepage;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// The settings and the channel secrets read together in one snapshot (<see cref="SettingsSnapshot"/>), so a delivery
/// and every retry of it send to the server the secrets were saved for, even if an admin saves another server and new
/// secrets meanwhile. A class rather than a record so no generated <c>ToString</c> ever prints the secrets.
/// </summary>
internal sealed class SecurityAlertConfig(SecurityAlertSettings settings, string? webhookUrl, string? webhookSecret, string? ntfyTopic, string? ntfyToken)
{
    public SecurityAlertSettings Settings { get; } = settings;

    public string? WebhookUrl { get; } = webhookUrl;

    public string? WebhookSecret { get; } = webhookSecret;

    public string? NtfyTopic { get; } = ntfyTopic;

    public string? NtfyToken { get; } = ntfyToken;

    public static async Task<SecurityAlertConfig> ReadAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var store = services.GetRequiredService<SettingsStore>();
        var secrets = services.GetRequiredService<SecretStore>();
        // Moves a plain address or topic an older version saved first; that one writes, so it runs before the snapshot.
        await SecurityAlertSettings.LoadAsync(store, secrets, cancellationToken);
        return await SettingsSnapshot.ReadAsync(services.GetRequiredService<HomePortDb>(), async () => new SecurityAlertConfig(
            await store.GetAsync<SecurityAlertSettings>(SecurityAlertSettings.Section, cancellationToken),
            await secrets.GetAsync(SecurityAlertSettings.WebhookUrlName, cancellationToken),
            await secrets.GetAsync(SecurityAlertSettings.WebhookSecretName, cancellationToken),
            await secrets.GetAsync(SecurityAlertSettings.NtfyTopicName, cancellationToken),
            await secrets.GetAsync(SecurityAlertSettings.NtfyTokenName, cancellationToken)), cancellationToken);
    }
}
