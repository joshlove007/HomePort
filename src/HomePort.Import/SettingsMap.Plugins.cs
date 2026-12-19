namespace HomePort.Import;

// The Chat, HealthChecks, Invites and ShuckStop plugins' keys, spread into the list in SettingsMap.cs. Their keys
// for what HomePort doesn't do yet (Pusher, chat sounds, Plex/Emby/Komga/Nextcloud provisioning) stay in the unmapped
// bag. Methods, not fields: static fields in partial files initialise in an unspecified order.
public static partial class SettingsMap
{
    private static SettingRule[] PluginSettings() =>
    [
        new("chat", "enabled", "CHAT-enabled", Flag, false),
        new("chat", "groupId", "CHAT-Auth-include", Number, 1),
        new("chat", "messageLoadLimit", "CHAT-messageLoadLimit", Number, 200),

        new("healthchecks", "enabled", "HEALTHCHECKS-enabled", Flag, false),
        new("healthchecks", "pingUrl", "HEALTHCHECKS-PingURL", Text, "https://hc-ping.com/"),
        new("healthchecks", "items", "HEALTHCHECKS-all-items", ValueKind.JsonText, ""),
        new("healthchecks", "unauthorizedIsUp", "HEALTHCHECKS-401-enabled", Flag, false),
        new("healthchecks", "forbiddenIsUp", "HEALTHCHECKS-403-enabled", Flag, false),
        new("healthchecks", "runGroupId", "HEALTHCHECKS-Auth-include", Number, 1),
        new("healthchecks", "cronEnabled", "HEALTHCHECKS-cron-run-enabled", Flag, false),
        new("healthchecks", "cronSchedule", "HEALTHCHECKS-cron-run-schedule", Text, "*/5 * * * *"),

        new("invites", "enabled", "INVITES-enabled", Flag, false),
        new("invites", "manageGroupId", "INVITES-Auth-include", Number, 1),
        new("invites", "maximumInvites", "INVITES-maximum-invites", Number, 0),
        new("invites", "allowDelete", "INVITES-allow-delete-include", Flag, false),

        new("shuckstop", "enabled", "SHUCKSTOP-enabled", Flag, false),
        new("shuckstop", "cronEnabled", "SHUCKSTOP-cron-run-enabled", Flag, false),
        new("shuckstop", "cronSchedule", "SHUCKSTOP-cron-run-schedule", Text, "*/5 * * * *"),
        new("shuckstop", "emails", "SHUCKSTOP-emails", Text, ""),
        new("shuckstop", "easystore", "SHUCKSTOP-easystore", Flag, false),
        new("shuckstop", "myBook", "SHUCKSTOP-my-book", Flag, false),
        new("shuckstop", "elements", "SHUCKSTOP-elements", Flag, false),
        new("shuckstop", "tb8", "SHUCKSTOP-8", Flag, false),
        new("shuckstop", "tb10", "SHUCKSTOP-10", Flag, false),
        new("shuckstop", "tb12", "SHUCKSTOP-12", Flag, false),
        new("shuckstop", "tb14", "SHUCKSTOP-14", Flag, false),
        new("shuckstop", "tb16", "SHUCKSTOP-16", Flag, false),
        new("shuckstop", "tb18", "SHUCKSTOP-18", Flag, false),
        new("shuckstop", "tb20", "SHUCKSTOP-20", Flag, false),
    ];
}
