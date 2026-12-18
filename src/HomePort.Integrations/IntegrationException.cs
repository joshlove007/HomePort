namespace HomePort.Integrations;

/// <summary>
/// Another app refused a call or answered with something HomePort couldn't read. The message names the app, the step
/// (method and path, never a query string) and the status, so it is safe to log and to show admins. Transport problems
/// stay <see cref="HttpRequestException"/>.
/// </summary>
public sealed class IntegrationException : Exception
{
    public IntegrationException()
    {
    }

    public IntegrationException(string message)
        : base(message)
    {
    }

    public IntegrationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public IntegrationException(string app, string step, int? status)
        : base(status is { } code ? $"{app} answered {code} to {step}" : $"{app} sent an answer to {step} that HomePort couldn't read")
    {
        Step = step;
        Status = status;
    }

    /// <summary>For example <c>POST /Users/AuthenticateByName</c>.</summary>
    public string? Step { get; }

    /// <summary>The HTTP status the app answered with, or null when the answer itself was the problem.</summary>
    public int? Status { get; }
}
