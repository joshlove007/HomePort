using System.Net;
using System.Net.Sockets;
using HomePort.Data;
using HomePort.Web.Users;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Web.SecurityAlerts;

/// <summary>
/// The "new device" check for admins: a sign-in's browser family and system (from its session's user agent) plus its
/// network (IPv4 /24, IPv6 /64) is a device key; a key an admin has never signed in with before is new. The first time
/// an admin is checked, the sessions they already had count as known, and an admin with nothing to go on learns their
/// first device without an alert.
/// </summary>
internal static class NewDevices
{
    public const int MaxPerUser = 100;

    /// <summary>"Firefox on Windows · 203.0.113.0/24".</summary>
    public static string Key(string? userAgent, string? address) => $"{SessionDisplay.Device(userAgent)} · {Network(address)}";

    /// <summary>The IPv4 /24 or IPv6 /64 of <paramref name="address"/>, or "unknown network".</summary>
    public static string Network(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return "unknown network";
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        var prefix = ip.AddressFamily == AddressFamily.InterNetwork ? 24 : 64;
        var bytes = ip.GetAddressBytes();
        for (var bit = prefix; bit < bytes.Length * 8; bit++)
        {
            bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
        }

        return $"{new IPAddress(bytes)}/{prefix}";
    }

    /// <summary>
    /// Records the device <paramref name="userId"/> signed in with at <paramref name="time"/> and returns its key when it
    /// was new for them (null when known, or the first one HomePort learns for them). The device is the one of the
    /// session the sign-in started (<paramref name="sessionId"/>, from its audit entry). When that session can't be read
    /// (an entry from before sign-in entries named their session, or a session already gone) the sign-in is skipped:
    /// no alert and nothing learned. A key from the address alone would read "Unknown browser" and never match a device
    /// seen before, so it could only raise false alerts.
    /// </summary>
    public static async Task<(string Key, string? Address)?> CheckAsync(
        HomePortDb db, int userId, string? sessionId, CancellationToken cancellationToken)
    {
        var session = sessionId is null ? null : await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.UserId == userId)
            .Select(s => new { s.Created, s.UserAgent, s.IpAddress })
            .FirstOrDefaultAsync(cancellationToken);
        if (session is null)
        {
            return null;
        }

        var address = session.IpAddress;
        var key = Key(session.UserAgent, address);
        var time = session.Created;

        var known = await db.KnownDevices.Where(d => d.UserId == userId).ToListAsync(cancellationToken);
        if (known.Count == 0)
        {
            // What they used before this sign-in: only sessions started before its own.
            var earlier = await db.Sessions.AsNoTracking()
                .Where(s => s.UserId == userId && s.Created < time)
                .OrderByDescending(s => s.Created)
                .Take(MaxPerUser)
                .Select(s => new { s.Created, s.UserAgent, s.IpAddress })
                .ToListAsync(cancellationToken);
            foreach (var seen in earlier.DistinctBy(s => Key(s.UserAgent, s.IpAddress)))
            {
                known.Add(Add(db, userId, Key(seen.UserAgent, seen.IpAddress), seen.Created));
            }
        }

        if (known.Find(d => d.Key == key) is { } device)
        {
            device.LastSeen = time > device.LastSeen ? time : device.LastSeen;
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }

        var firstEver = known.Count == 0;
        Add(db, userId, key, time);
        foreach (var stale in known.OrderByDescending(d => d.LastSeen).Skip(MaxPerUser - 1))
        {
            db.KnownDevices.Remove(stale);
        }

        await db.SaveChangesAsync(cancellationToken);
        return firstEver ? null : (key, address);
    }

    private static KnownDevice Add(HomePortDb db, int userId, string key, DateTime time)
    {
        var device = new KnownDevice { UserId = userId, Key = key, FirstSeen = time, LastSeen = time };
        db.KnownDevices.Add(device);
        return device;
    }
}
