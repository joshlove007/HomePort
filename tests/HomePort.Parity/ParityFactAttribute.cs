namespace HomePort.Parity;

/// <summary>
/// A parity test: runs only when <c>HOMEPORT_PARITY=1</c>, because it needs Docker and throwaway Organizr containers.
/// Everywhere else (including CI's default test run) it shows up as skipped.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ParityFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "HOMEPORT_PARITY";

    public ParityFactAttribute(
        [System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!IsEnabled)
        {
            Skip = $"Parity tests need Docker; set {EnvironmentVariable}=1 to run them.";
        }
    }

    public static bool IsEnabled => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";
}
