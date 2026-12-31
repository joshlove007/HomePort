using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Users;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;

namespace HomePort.Tests;

/// <summary>What an open admin page (<see cref="AdminPage"/>) shows after a change was saved or refused.</summary>
public sealed class AdminPageRefreshTests : IClassFixture<HomePortFactory>
{
    private readonly HomePortFactory _factory;

    public AdminPageRefreshTests(HomePortFactory factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_change_saved_from_a_dialog_draws_the_list_behind_it_again()
    {
        await using var open = await OpenAsync("refresh-saved");

        // A dialog's Save calls the page's method directly: no event of the page itself, so nothing else draws it again.
        var error = await open.RunAsync(page => page.AddAsync("From a dialog"));

        Assert.Null(error);
        Assert.Contains("[From a dialog]", await open.HtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_change_refused_after_signing_out_reads_the_page_again_and_offers_to_sign_in()
    {
        await using var open = await OpenAsync("refresh-refused");
        await _factory.UpdateAsync(db => UserRules.RevokeSessionsAsync(db, open.User.Id, DateTime.UtcNow, Ct));

        var error = await open.RunAsync(page => page.AddAsync("Never saved"));

        Assert.Equal(AdminError.NotAuthorized, error);
        var html = await open.HtmlAsync();
        Assert.DoesNotContain("Never saved", html, StringComparison.Ordinal);
        // The count is the key of the controls that save at once, so they're made again with what is saved.
        Assert.Contains("refusals: 1", html, StringComparison.Ordinal);
        Assert.Contains("loads: 2", html, StringComparison.Ordinal);
        var toast = Assert.Single(open.Snackbar.ShownSnackbars);
        Assert.Equal(AdminPage.SignedOutMessage, toast.Message);
    }

    [Fact]
    public async Task A_change_refused_for_another_reason_says_that_reason()
    {
        await using var open = await OpenAsync("refresh-reason");

        await open.RunAsync(page => page.RefuseAsync(AdminError.Invalid("name")));
        await open.RunAsync(page => page.RefuseAsync(AdminError.NotAuthorized));

        // Still signed in as a co-admin, so signing in again wouldn't help.
        Assert.Equal(["name is invalid", AdminError.NotAuthorized.Message], open.Snackbar.ShownSnackbars.Select(s => s.Message));
    }

    [Theory]
    [InlineData("http://localhost/", "/signin")]
    [InlineData("http://localhost/admin/tabs?edit=3", "/signin?rd=%2Fadmin%2Ftabs%3Fedit%3D3")]
    public void Signing_in_again_comes_back_to_the_same_page(string page, string expected) =>
        Assert.Equal(expected, AuthSetup.SignInUrl(new TestNavigation(page)));

    private async Task<OpenPage> OpenAsync(string username)
    {
        var user = await _factory.AddUserAsync(username, GroupLevels.CoAdmin);
        using var client = await _factory.SignedInClientAsync(user);
        var session = await _factory.QueryAsync(db => db.Sessions.SingleAsync(s => s.UserId == user.Id, Ct));
        return await OpenPage.RenderAsync(_factory.Services, user, session.Id);
    }

    /// <summary>A list page as the admin ones are: it shows what its last load read.</summary>
    private sealed class ListPage : AdminPage
    {
        private List<string> _names = [];
        private int _loads;

        private protected override bool ReloadsWhenRefused => true;

        private protected override async Task LoadAsync()
        {
            _names = await ReadAsync(db => db.Categories.OrderBy(c => c.Id).Select(c => c.Name).ToListAsync(Ct));
            _loads++;
        }

        public Task<AdminError?> AddAsync(string name) => ChangeAsync(async (db, _) =>
        {
            db.Categories.Add(new Category { Name = name, CategoryId = 900 });
            await db.SaveChangesAsync(Ct);
            return null;
        }, "Added");

        public Task<AdminError?> RefuseAsync(AdminError error) => ChangeAsync((_, _) => Task.FromResult<AdminError?>(error), "Never");

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"{string.Concat(_names.Select(name => $"[{name}]"))} refusals: {Refusals} loads: {_loads}");
    }

    private sealed class OpenPage : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope;
        private readonly HtmlRenderer _renderer;
        private Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent _root;
        private ListPage _page = default!;

        private OpenPage(IServiceProvider services, User user)
        {
            _scope = services.CreateAsyncScope();
            User = user;
            ((IHostEnvironmentNavigationManager)_scope.ServiceProvider.GetRequiredService<NavigationManager>()).Initialize("http://localhost/", "http://localhost/admin/tabs");
            Snackbar = _scope.ServiceProvider.GetRequiredService<ISnackbar>();
            _renderer = new HtmlRenderer(_scope.ServiceProvider, NullLoggerFactory.Instance);
        }

        public User User { get; }

        public ISnackbar Snackbar { get; }

        public static async Task<OpenPage> RenderAsync(IServiceProvider services, User user, string sessionId)
        {
            var open = new OpenPage(services, user);
            var caller = Sessions.CreatePrincipal(user.Id, user.Username, user.GroupId, sessionId);
            RenderFragment page = builder =>
            {
                builder.OpenComponent<ListPage>(0);
                builder.AddComponentReferenceCapture(1, instance => open._page = (ListPage)instance);
                builder.CloseComponent();
            };
            open._root = await open._renderer.Dispatcher.InvokeAsync(() => open._renderer.RenderComponentAsync<CascadingValue<Task<AuthenticationState>>>(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["Value"] = Task.FromResult(new AuthenticationState(caller)),
                    ["ChildContent"] = page,
                })));
            return open;
        }

        public Task<AdminError?> RunAsync(Func<ListPage, Task<AdminError?>> action) => _renderer.Dispatcher.InvokeAsync(() => action(_page));

        public Task<string> HtmlAsync() => _renderer.Dispatcher.InvokeAsync(_root.ToHtmlString);

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _scope.DisposeAsync();
        }
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation(string page) => Initialize("http://localhost/", page);
    }
}
