using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;

[assembly: AssemblyFixture(typeof(HomePort.Parity.ParityEnvironment))]

// Organizr rewrites config.php on every settings save; cases running side by side would read it half-written.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace HomePort.Parity;

[Flags]
public enum Baselines
{
    Fork = 1,
    Upstream = 2,
    Both = Fork | Upstream,
}

/// <summary>What HomePort and the baselines answered to one request.</summary>
public sealed record ParityResult(ResponseSnapshot HomePort, IReadOnlyList<ResponseSnapshot> Baselines)
{
    public ResponseSnapshot Baseline => Baselines[0];
}

/// <summary>
/// The targets every parity case talks to, started once per test run when <c>HOMEPORT_PARITY=1</c>: the fork and upstream
/// Organizr containers and HomePort in memory, all seeded with the same <see cref="FakeInstall"/>. Containers are removed
/// when the run ends, including when start-up or a test fails.
/// </summary>
public sealed class ParityEnvironment : IAsyncLifetime
{
    public const string HomePortName = "HomePort";

    /// <summary>Set to <c>upstream</c> to put the upstream image where HomePort goes: a self-check of the harness and the cases.</summary>
    public const string CandidateVariable = "HOMEPORT_PARITY_CANDIDATE";

    private readonly List<IAsyncDisposable> _owned = [];
    private string? _workDirectory;
    private ParityTarget? _fork;
    private ParityTarget? _upstream;
    private ParityTarget? _homePort;
    private bool _homePortAcceptsApiKey;

    public FakeInstall Install { get; } = new();

    public ParityTarget Fork => _fork ?? throw NotStarted();

    public ParityTarget Upstream => _upstream ?? throw NotStarted();

    public ParityTarget HomePort => _homePort ?? throw NotStarted();

    public async ValueTask InitializeAsync()
    {
        if (!ParityFactAttribute.IsEnabled)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var cancellationToken = timeout.Token;
        _workDirectory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "parity-work", Guid.NewGuid().ToString("N"))).FullName;

        Exception? failure = null;
        Task<OrganizrContainer>[] containers = [];
        try
        {
            await Docker.RemoveOrphansAsync(cancellationToken);
            containers =
            [
                OrganizrContainer.StartAsync(OrganizrBaseline.Fork, Install, _workDirectory, cancellationToken),
                OrganizrContainer.StartAsync(OrganizrBaseline.Upstream, Install, _workDirectory, cancellationToken),
            ];

            if (!SelfCheck)
            {
                var homePort = new HomePortInstance(Path.Combine(_workDirectory, "homeport"));
                _owned.Add(homePort);
                await homePort.SeedAsync(Install, cancellationToken);
                _homePort = new ParityTarget(HomePortName, homePort.CreateParityClient(), Install, isHomePort: true);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // Wait for both containers even if something failed, so every started container is known and gets removed.
        try
        {
            await Task.WhenAll(containers);
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        foreach (var container in containers.Where(c => c.IsCompletedSuccessfully).Select(c => c.Result))
        {
            _owned.Add(container);
            var target = new ParityTarget($"Organizr {container.Baseline.ToString().ToLowerInvariant()}", container.Client, Install);
            if (container.Baseline == OrganizrBaseline.Fork)
            {
                _fork = target;
            }
            else
            {
                _upstream = target;
            }
        }

        if (SelfCheck && _upstream is not null)
        {
            _homePort = new ParityTarget("Organizr upstream (in HomePort's place)", _upstream.Client, Install, isHomePort: true);
        }

        if (failure is null)
        {
            try
            {
                _homePortAcceptsApiKey = await ProbeApiKeyAsync(HomePort, cancellationToken);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        if (failure is not null)
        {
            await DisposeAsync();
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in _owned)
        {
            await owned.DisposeAsync();
        }

        _owned.Clear();

        // Pooled SQLite connections keep HomePort's database open, which stops the delete on Windows.
        SqliteConnection.ClearAllPools();
        if (_workDirectory is not null && Directory.Exists(_workDirectory))
        {
            try
            {
                Directory.Delete(_workDirectory, recursive: true);
            }
            catch (IOException)
            {
                // A file still in use; it's under the build output and goes with the next clean.
            }
        }
    }

    /// <summary>
    /// Sends <paramref name="request"/> to HomePort and to each baseline and fails with the differences no documented
    /// divergence explains. Skips the case while HomePort doesn't have the route yet (its catch-all 404 answers).
    /// </summary>
    public async Task<ParityResult> AssertSameAsync(ParityRequest request, ParityRules? rules = null, Baselines baselines = Baselines.Fork)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        rules ??= ParityRules.Default;
        SkipUnlessApiKeyAccepted(request);

        var homePort = await HomePort.SendAsync(request, cancellationToken);
        var answers = new List<ResponseSnapshot>();
        foreach (var target in Targets(baselines))
        {
            var baseline = await target.SendAsync(request, cancellationToken);
            ParityAssert.SkipIfMissing(homePort, request, baseline);
            ParityAssert.Same(request, baseline, homePort, rules);
            answers.Add(baseline);
        }

        return new ParityResult(homePort, answers);
    }

    /// <summary>The same request to every target in <paramref name="baselines"/> plus HomePort, without comparing.</summary>
    public async Task<ParityResult> SendAsync(ParityRequest request, Baselines baselines = Baselines.Fork)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var homePort = await HomePort.SendAsync(request, cancellationToken);
        var answers = new List<ResponseSnapshot>();
        foreach (var target in Targets(baselines))
        {
            answers.Add(await target.SendAsync(request, cancellationToken));
        }

        return new ParityResult(homePort, answers);
    }

    /// <summary>
    /// Skips a case sent with the API key while HomePort doesn't accept the key. Decided once per run by
    /// <see cref="ProbeApiKeyAsync"/>; once the probe passes, a 401 to the key is an ordinary failure.
    /// </summary>
    public void SkipUnlessApiKeyAccepted(ParityRequest request)
    {
        if (request.WithApiKey && !_homePortAcceptsApiKey)
        {
            Assert.Skip("HomePort doesn't accept the install's API key yet (GET /api/v2/auth/0 isn't 200 with the Token header and 401 without); this case runs once it does.");
        }
    }

    public IEnumerable<ParityTarget> Targets(Baselines baselines)
    {
        if (baselines.HasFlag(Baselines.Fork))
        {
            yield return Fork;
        }

        if (baselines.HasFlag(Baselines.Upstream))
        {
            yield return Upstream;
        }
    }

    /// <summary>The key works when the forward-auth check for Admins (level 0) passes with it and fails without it.</summary>
    private static async Task<bool> ProbeApiKeyAsync(ParityTarget homePort, CancellationToken cancellationToken)
    {
        var probe = ParityRequest.Get("/api/v2/auth/0");
        var withKey = await homePort.SendAsync(probe with { WithApiKey = true }, cancellationToken);
        var withoutKey = await homePort.SendAsync(probe, cancellationToken);
        return withKey.Status == 200 && withoutKey.Status == 401;
    }

    private static bool SelfCheck => Environment.GetEnvironmentVariable(CandidateVariable) == "upstream";

    private static InvalidOperationException NotStarted() =>
        new($"The parity environment isn't running; set {ParityFactAttribute.EnvironmentVariable}=1.");
}
