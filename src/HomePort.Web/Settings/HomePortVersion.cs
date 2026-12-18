using System.Reflection;

namespace HomePort.Web.Settings;

/// <summary>HomePort's version as the build stamped it (<c>1.2.3+&lt;commit&gt;</c> splits into both parts).</summary>
internal static class HomePortVersion
{
    private static readonly string Informational =
        typeof(HomePortVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    public static string Text { get; } = Informational.Split('+')[0];

    public static string Commit { get; } = Informational.Contains('+', StringComparison.Ordinal) ? Informational.Split('+')[1] : "n/a";
}
