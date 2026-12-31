using System.Data.Common;
using HomePort.Data;
using HomePort.Web.Components.Layout;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomePort.Tests;

/// <summary>
/// Someone clicks on before a page has loaded, so its request is cancelled halfway. Blazor still renders a page whose
/// OnInitializedAsync was cancelled, with whatever it had by then, and that mustn't fail or fill the log with errors.
/// </summary>
public sealed class CancelledPageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Pages => [.. typeof(HomePortHeader).Assembly.GetTypes()
        .SelectMany(type => type.GetCustomAttributes(typeof(RouteAttribute), false).Cast<RouteAttribute>())
        .Select(route => route.Template).Where(route => !route.Contains('{', StringComparison.Ordinal)).Distinct().Order()];

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task A_page_nobody_waits_for_any_more_logs_no_error(string path)
    {
        using var factory = new HomePortFactory();
        var admin = await factory.AddUserAsync("root", GroupLevels.Admin);
        using var client = factory.AnonymousClient();
        using var signIn = await client.GetAsync(new Uri($"/test/signin?user={admin.Id}", UriKind.Relative), Ct);
        var cookies = string.Join("; ", signIn.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));

        // How often a whole request looks at whether it's cancelled, then once cancelled at each of those moments.
        var looks = await RequestAsync(int.MaxValue);
        Assert.InRange(looks, 5, 500);
        var before = factory.Logs.Entries.Count;
        for (var look = 1; look <= looks; look++)
        {
            await RequestAsync(look);
        }

        Assert.Empty(factory.Logs.Entries.Skip(before).Where(e => e.Level >= LogLevel.Error).Select(e => $"{e.Category}: {e.Message}").Distinct());

        async Task<int> RequestAsync(int cancelAt)
        {
            using var lifetime = new CancelAt(cancelAt);
            try
            {
                await factory.Server.SendAsync(http =>
                {
                    (http.Request.Method, http.Request.Scheme, http.Request.Host, http.Request.Path) = ("GET", "http", new HostString("localhost"), path);
                    http.Request.Headers.Cookie = cookies;
                    http.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
                }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // The server drops it.
            }

            return lifetime.Looks;
        }
    }

    [Fact]
    public async Task A_real_error_while_someone_leaves_is_still_logged()
    {
        using var lifetime = new CancelAt(int.MaxValue);
        var failing = new FailingReads(lifetime);
        using var factory = new HomePortFactory { TestServices = services => services.ConfigureDbContext<HomePortDb>(options => options.AddInterceptors(failing)) };
        var admin = await factory.AddUserAsync("root", GroupLevels.Admin);
        using var client = factory.AnonymousClient();
        using var signIn = await client.GetAsync(new Uri($"/test/signin?user={admin.Id}", UriKind.Relative), Ct);
        var cookies = string.Join("; ", signIn.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));

        failing.On = true;
        await Record.ExceptionAsync(() => factory.Server.SendAsync(http =>
        {
            (http.Request.Method, http.Request.Scheme, http.Request.Host, http.Request.Path) = ("GET", "http", new HostString("localhost"), "/account/security");
            http.Request.Headers.Cookie = cookies;
            http.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        }, CancellationToken.None));

        Assert.True(lifetime.RequestAborted.IsCancellationRequested);
        // Not only Entity Framework's own entry: the request's failure as well.
        Assert.Contains(factory.Logs.Entries, e => e.Level >= LogLevel.Error && e.Message.Contains(FailingReads.Problem, StringComparison.Ordinal)
            && !e.Category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
    }

    // The person leaves, and at that moment the database fails.
    private sealed class FailingReads(CancelAt lifetime) : DbCommandInterceptor
    {
        public const string Problem = "the disk is broken";

        public bool On { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!On)
            {
                return ValueTask.FromResult(result);
            }

            lifetime.Abort();
            throw new InvalidOperationException(Problem);
        }
    }

    // The person leaves when the request looks for the n-th time.
    private sealed class CancelAt(int look) : IHttpRequestLifetimeFeature, IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        private int _looks;

        public int Looks => _looks;

        public CancellationToken RequestAborted
        {
            get
            {
                if (Interlocked.Increment(ref _looks) == look)
                {
                    _source.Cancel();
                }

                return _source.Token;
            }

            set => throw new NotSupportedException();
        }

        public void Abort() => _source.Cancel();

        public void Dispose() => _source.Dispose();
    }
}
