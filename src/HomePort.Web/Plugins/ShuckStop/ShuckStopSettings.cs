using System.Text.Json;

namespace HomePort.Web.Plugins.ShuckStop;

/// <summary>
/// The ShuckStop plugin's settings section <c>shuckstop</c> (docs/import.md): which external drives to watch for and
/// who hears about deals. Organizr compared a deal list it bundled; HomePort doesn't ship one, so the deals come from
/// a feed address the admin sets (<see cref="FeedUrl"/>, format in docs/plugins.md).
/// </summary>
internal sealed class ShuckStopSettings
{
    public const string Section = "shuckstop";

    public const string DefaultSchedule = "*/5 * * * *";

    public static readonly int[] Capacities = [8, 10, 12, 14, 16, 18, 20];

    public static readonly (string Key, string Label)[] Families =
    [
        ("easystore", "WD easystore"),
        ("my-book", "WD My Book"),
        ("elements", "WD Elements"),
    ];

    public bool Enabled { get; set; }

    public bool CronEnabled { get; set; }

    public string CronSchedule { get; set; } = DefaultSchedule;

    /// <summary><c>SHUCKSTOP-emails</c>: who gets the deals, separated by commas.</summary>
    public string Emails { get; set; } = string.Empty;

    public bool Easystore { get; set; }

    public bool MyBook { get; set; }

    public bool Elements { get; set; }

    public bool Tb8 { get; set; }

    public bool Tb10 { get; set; }

    public bool Tb12 { get; set; }

    public bool Tb14 { get; set; }

    public bool Tb16 { get; set; }

    public bool Tb18 { get; set; }

    public bool Tb20 { get; set; }

    /// <summary>HomePort's own: where the deal list is read from (http or https JSON).</summary>
    public string FeedUrl { get; set; } = string.Empty;

    public bool Watches(string family) => family switch
    {
        "easystore" => Easystore,
        "my-book" => MyBook,
        "elements" => Elements,
        _ => false,
    };

    public bool Watches(int capacityTb) => capacityTb switch
    {
        8 => Tb8,
        10 => Tb10,
        12 => Tb12,
        14 => Tb14,
        16 => Tb16,
        18 => Tb18,
        20 => Tb20,
        _ => false,
    };

    public List<string> EmailList() =>
        Emails.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static async Task<ShuckStopSettings> ReadAsync(Data.SettingsStore settings, CancellationToken cancellationToken)
    {
        try
        {
            return await settings.GetAsync<ShuckStopSettings>(Section, cancellationToken);
        }
        catch (JsonException)
        {
            return new ShuckStopSettings();
        }
    }
}

/// <summary>Deals already emailed, so each goes out once (settings section <c>shuckstop.sent</c>, the newest few hundred).</summary>
internal sealed class ShuckStopSent
{
    public const string Section = "shuckstop.sent";

    public const int Keep = 500;

    public List<string> Ids { get; set; } = [];
}
