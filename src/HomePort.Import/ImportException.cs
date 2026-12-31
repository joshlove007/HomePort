namespace HomePort.Import;

/// <summary>An import can't go ahead (unreadable or unsafe input). The message is meant for the admin and never holds a secret.</summary>
public sealed class ImportException : Exception
{
    /// <summary>The report of the run that stopped, when it says what has to be agreed to first (<see cref="ImportReport.Joining"/>).</summary>
    public ImportReport? Report { get; init; }

    public ImportException()
    {
    }

    public ImportException(string message)
        : base(message)
    {
    }

    public ImportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
