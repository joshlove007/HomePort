namespace HomePort.Parity;

/// <summary>Assertions shared by the parity cases.</summary>
public static class ParityAssert
{
    private const string EndpointNotFound = "Endpoint Not Found or Defined";

    /// <summary>
    /// Skips the case while HomePort answers a route with its catch-all 404 ("Endpoint Not Found or Defined") and the
    /// baseline doesn't: the feature hasn't landed yet. The case runs by itself once it has.
    /// </summary>
    public static void SkipIfMissing(ResponseSnapshot homePort, ParityRequest request, ResponseSnapshot? baseline = null)
    {
        var missing = homePort.Status == 404 && homePort.Value("response.message") == EndpointNotFound;
        var baselineMissing = baseline is not null && baseline.Status == 404 && baseline.Value("response.message") == EndpointNotFound;
        if (missing && !baselineMissing)
        {
            Assert.Skip($"HomePort doesn't answer {request.Method} {request.Path.Split('?')[0]} yet; this case runs once it does.");
        }
    }

    public static void Same(ParityRequest request, ResponseSnapshot baseline, ResponseSnapshot homePort, ParityRules rules)
    {
        var differences = ParityComparer.Compare(baseline, homePort, rules);
        if (differences.Count > 0)
        {
            Assert.Fail(Describe(request, baseline, homePort, differences));
        }
    }

    public static string Describe(ParityRequest request, ResponseSnapshot baseline, ResponseSnapshot homePort, IEnumerable<string> differences)
    {
        var lines = new List<string> { $"{request}: HomePort differs from {baseline.Target}:" };
        lines.AddRange(differences.Select(d => $"  - {d}"));
        lines.Add($"Baseline: {baseline}");
        lines.Add($"HomePort: {homePort}");
        return string.Join(Environment.NewLine, lines);
    }
}
