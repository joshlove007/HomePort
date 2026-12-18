using System.Text.Json;

namespace HomePort.Parity;

/// <summary>
/// Switches settings on for one case and back afterwards, on HomePort and the fork, with <c>PUT /api/v2/config</c> and
/// the API key. Cases run one at a time, so a module turned on here never changes another case's answer.
/// </summary>
public static class ConfigSwitch
{
    public static async Task WithConfigAsync(this ParityEnvironment env, IReadOnlyDictionary<string, object> on, IReadOnlyDictionary<string, object> off, Func<Task> body)
    {
        env.SkipUnlessApiKeyAccepted(ParityRequest.Put("/api/v2/config") with { WithApiKey = true });
        try
        {
            // Inside the try: if the fork's save fails after HomePort's went through, HomePort is still switched back.
            await SetAsync(env, on);
            await body();
        }
        finally
        {
            await SetAsync(env, off);
        }
    }

    private static async Task SetAsync(ParityEnvironment env, IReadOnlyDictionary<string, object> values)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var save = ParityRequest.Put("/api/v2/config") with { WithApiKey = true, Json = JsonSerializer.Serialize(values) };
        foreach (var target in new[] { env.HomePort, env.Fork })
        {
            var answer = await target.SendAsync(save, cancellationToken);
            if (answer.Status != 200)
            {
                throw new InvalidOperationException($"{target.Name}: saving {string.Join(", ", values.Keys)} failed: {answer}");
            }

            // Organizr reads its config through PHP's code cache, which notices a save only after a couple of seconds.
            foreach (var (key, value) in values)
            {
                var expected = JsonSerializer.SerializeToNode(value);
                for (var attempt = 1; ; attempt++)
                {
                    var read = await target.SendAsync(ParityRequest.Get($"/api/v2/config/{key}") with { WithApiKey = true }, cancellationToken);
                    // Organizr reads a switched-off flag back as null or "".
                    var actual = read.Node("response.data");
                    if (ParityComparer.SameValue(expected, actual) || (value is false && actual?.ToString() is null or ""))
                    {
                        break;
                    }

                    if (attempt == 30)
                    {
                        throw new InvalidOperationException($"{target.Name}: {key} still reads {read.Value("response.data")} after saving {expected}.");
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                }
            }
        }
    }
}
