using System.Text.Json.Serialization;

namespace HomePort.Web.Https;

[JsonConverter(typeof(JsonStringEnumConverter<VisitorDoor>))]
public enum VisitorDoor
{
    /// <summary>The http port, where a reverse proxy comes in.</summary>
    Http,

    /// <summary>HomePort's own https port.</summary>
    Https,

    /// <summary>The plain http port beside it.</summary>
    Redirect,
}

/// <param name="Peer">The other end of the connection.</param>
/// <param name="Address">Who HomePort takes the visitor to be; null when it can't know.</param>
/// <param name="AtHome">A private address, so rules for the LAN may count.</param>
/// <param name="Why">Why <paramref name="Address"/> is unknown.</param>
public sealed record SeenVisitor(
    VisitorDoor Door, string? Peer, string? Address, bool AtHome, [property: JsonConverter(typeof(JsonStringEnumConverter<UnknownPeer>))] UnknownPeer? Why);

/// <param name="Last">When it was seen last.</param>
internal sealed record VisitorSeen(SeenVisitor Visitor, DateTime Last, long Requests);

/// <summary>
/// The latest addresses HomePort saw, for an Admin to check that it sees visitors and not Docker (docs/https.md). In memory
/// only, and only while HomePort's own https isn't off.
/// </summary>
internal sealed class SeenVisitors(TimeProvider time)
{
    public const int Keep = 30;

    private readonly Lock _lock = new();
    private readonly Dictionary<SeenVisitor, VisitorSeen> _seen = [];

    public void Add(SeenVisitor visitor)
    {
        lock (_lock)
        {
            _seen[visitor] = new VisitorSeen(visitor, time.GetUtcNow().UtcDateTime, (_seen.GetValueOrDefault(visitor)?.Requests ?? 0) + 1);
            if (_seen.Count > Keep)
            {
                _seen.Remove(_seen.Values.MinBy(seen => seen.Last)!.Visitor);
            }
        }
    }

    /// <summary>The latest first.</summary>
    public IReadOnlyList<VisitorSeen> Latest()
    {
        lock (_lock)
        {
            return [.. _seen.Values.OrderByDescending(seen => seen.Last)];
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _seen.Clear();
        }
    }
}
