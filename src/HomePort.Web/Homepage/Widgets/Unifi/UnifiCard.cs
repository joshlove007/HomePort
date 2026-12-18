using System.Globalization;
using System.Text.Json;

namespace HomePort.Web.Homepage.Widgets.Unifi;

/// <summary>One line of a subsystem: a label and its formatted value.</summary>
internal sealed record UnifiStat(string Label, string Value);

/// <summary>A subsystem on the card (WAN, Internet, WiFi, LAN, VPN...) with its status and counters.</summary>
internal sealed record UnifiSubsystem(string Name, string Status, string StatusText, IReadOnlyList<UnifiStat> Stats)
{
    public bool Ok => Status == "ok";

    public bool Warning => Status == "warning";

    public bool Error => Status == "error";
}

/// <summary>Turns the controller's <c>stat/health</c> answer into what the card shows. Only what's present is shown.</summary>
internal static class UnifiCard
{
    private const int MaxSubsystems = 20;
    private const int MaxText = 80;

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wan"] = "WAN",
        ["www"] = "Internet",
        ["wlan"] = "WiFi",
        ["lan"] = "LAN",
        ["vpn"] = "VPN",
    };

    public static IReadOnlyList<UnifiSubsystem> Subsystems(JsonElement? health)
    {
        if (health is not { ValueKind: JsonValueKind.Object } body ||
            !body.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. data.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object && Text(item, "subsystem") is not null)
            .Take(MaxSubsystems)
            .Select(Subsystem)];
    }

    private static UnifiSubsystem Subsystem(JsonElement item)
    {
        var key = Text(item, "subsystem")!;
        var status = Text(item, "status")?.ToLowerInvariant() switch
        {
            "ok" => "ok",
            "warning" => "warning",
            "error" => "error",
            _ => "unknown",
        };
        return new UnifiSubsystem(Names.GetValueOrDefault(key, key.ToUpperInvariant()), status, char.ToUpperInvariant(status[0]) + status[1..], Stats(item, key).ToList());
    }

    private static IEnumerable<UnifiStat> Stats(JsonElement item, string key)
    {
        if ((Number(item, "num_user") ?? Number(item, "num_sta")) is { } clients)
        {
            yield return new("Clients", Count(clients));
        }

        foreach (var (field, label) in new[] { ("num_guest", "Guests"), ("num_ap", "Access points"), ("num_sw", "Switches"), ("num_gw", "Gateways"), ("remote_user_num_active", "VPN clients") })
        {
            if (Number(item, field) is { } count)
            {
                yield return new(label, Count(count));
            }
        }

        foreach (var (field, label) in new[] { ("num_disconnected", "Disconnected"), ("num_pending", "Pending") })
        {
            if (Number(item, field) is > 0 and var count)
            {
                yield return new(label, Count(count));
            }
        }

        foreach (var (field, label) in new[] { ("gw_name", "Gateway"), ("isp_name", "ISP") })
        {
            if (Text(item, field) is { } text)
            {
                yield return new(label, text);
            }
        }

        if (Number(item, "latency") is { } latency)
        {
            yield return new("Latency", Milliseconds(latency));
        }

        // On the WAN side received is downloaded; on the LAN and WiFi side it's what the network got from clients.
        var internet = key is "wan" or "www";
        if (Number(item, "rx_bytes-r") is { } received)
        {
            yield return new(internet ? "Download" : "Received", Rate(received * 8));
        }

        if (Number(item, "tx_bytes-r") is { } sent)
        {
            yield return new(internet ? "Upload" : "Sent", Rate(sent * 8));
        }

        if (Number(item, "xput_down") is { } speedDown)
        {
            yield return new("Speedtest down", Rate(speedDown * 1_000_000));
        }

        if (Number(item, "xput_up") is { } speedUp)
        {
            yield return new("Speedtest up", Rate(speedUp * 1_000_000));
        }

        if (Number(item, "speedtest_ping") is { } ping)
        {
            yield return new("Speedtest ping", Milliseconds(ping));
        }
    }

    /// <summary>Bits per second, in the largest unit that keeps the number at least 1.</summary>
    internal static string Rate(double bitsPerSecond)
    {
        string[] units = ["bps", "Kbps", "Mbps", "Gbps", "Tbps"];
        var unit = 0;
        while (Math.Abs(bitsPerSecond) >= 1000 && unit < units.Length - 1)
        {
            bitsPerSecond /= 1000;
            unit++;
        }

        return unit == 0
            ? $"{bitsPerSecond.ToString("0", CultureInfo.InvariantCulture)} {units[unit]}"
            : $"{bitsPerSecond.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private static string Count(double value) => value.ToString("0", CultureInfo.InvariantCulture);

    private static string Milliseconds(double value) => $"{value.ToString("0", CultureInfo.InvariantCulture)} ms";

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text.Length > MaxText ? text[..MaxText] : text
            : null;

    /// <summary>A finite number, also when the controller sends it as a string.</summary>
    private static double? Number(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return null;
        }

        var number = value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => double.NaN,
        };
        return double.IsFinite(number) ? number : null;
    }
}
