namespace HomePort.Data;

/// <summary>
/// Organizr-compatible group levels. Lower is more privileged; a check "level N" passes when the caller's group id is
/// at most N. Custom groups use 5 and up.
/// </summary>
public static class GroupLevels
{
    public const int Admin = 0;
    public const int CoAdmin = 1;
    public const int SuperUser = 2;
    public const int PowerUser = 3;
    public const int User = 4;

    /// <summary>A threshold, not a group: any signed-in user.</summary>
    public const int AnySignedIn = 998;

    /// <summary>Not signed in. Also a real group row; as a threshold it means everyone.</summary>
    public const int Guest = 999;

    public const int Max = 999;

    /// <summary>The level rule used everywhere: is <paramref name="callerGroupId"/> allowed where <paramref name="maxLevel"/> is required?</summary>
    public static bool Allows(int callerGroupId, int maxLevel) => callerGroupId <= maxLevel;
}
