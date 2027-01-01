using System.Reflection;
using System.Security.Claims;
using HomePort.Data;
using HomePort.Tests.Dock;
using HomePort.Web.Auth;
using HomePort.Web.Components.Admin;
using HomePort.Web.Dock;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;

namespace HomePort.Tests;

/// <summary>"Add tab" while HomePort is still looking whether the app can be docked: it waits, and only as long as the editor is open.</summary>
public sealed class TabDialogLookTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Patient = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Without_closing_the_tab_is_saved_once_the_look_is_over()
    {
        await using var lab = await Lab.OpenAsync();
        var adding = await lab.AddAsync();
        Assert.Equal(0, lab.Saves);

        lab.App.Answer.SetResult();
        await adding.WaitAsync(Patient, Ct);

        Assert.Equal(1, lab.Saves);
    }

    [Fact]
    public async Task Closing_the_editor_ends_the_wait_and_the_look_and_saves_nothing()
    {
        await using var lab = await Lab.OpenAsync();
        var adding = await lab.AddAsync();

        await lab.OnPageAsync(() => lab.Dialog.Close(DialogResult.Cancel()));

        await adding.WaitAsync(Patient, Ct);
        await lab.App.GivenUp.Task.WaitAsync(Patient, Ct);
        Assert.Equal(0, lab.Saves);
    }

    [Fact]
    public async Task Cancel_ends_the_wait_even_while_it_asks_about_unsaved_edits()
    {
        await using var lab = await Lab.OpenAsync();
        var adding = await lab.AddAsync();
        lab.Tab.Name = "Edited";

        await lab.OnPageAsync(() => lab.Dialog.Close(DialogResult.Cancel()));

        await adding.WaitAsync(Patient, Ct);
        lab.App.Answer.SetResult();
        Assert.Equal(0, lab.Saves);
        Assert.False(lab.Dialog.Result.IsCompleted);
    }

    [Fact]
    public async Task After_an_offer_another_address_is_waited_for_too()
    {
        await using var lab = await Lab.OpenAsync();
        var first = await lab.AddAsync();
        lab.App.Manifest = FakeDockApp.DefaultManifest;
        lab.App.Answer.SetResult();
        await first.WaitAsync(Patient, Ct);
        Assert.Equal(0, lab.Saves);

        lab.App.Again();
        await lab.TypeAddressAsync("https://other.example.test/");
        var second = await lab.AddAsync();
        Assert.Equal(0, lab.Saves);
        lab.App.Answer.SetResult();
        await second.WaitAsync(Patient, Ct);

        Assert.Equal(1, lab.Saves);
    }

    /// <summary>The real editor in the real dialog provider, with an app that answers when it's told to.</summary>
    private sealed class Lab : IAsyncDisposable
    {
        private readonly HomePortFactory _host;
        private readonly AsyncServiceScope _scope;
        private readonly PageRenderer _renderer;

        private Lab(HomePortFactory host, AsyncServiceScope scope, SlowApp app)
        {
            (_host, _scope, App) = (host, scope, app);
            _renderer = new PageRenderer(scope.ServiceProvider);
        }

        public SlowApp App { get; }

        public Tab Tab { get; } = new() { Name = "Slow", Image = "dashboard-icons::ship", Url = "https://slow.example.test/", Enabled = true, GroupId = GroupLevels.User, Type = TabType.Iframe };

        public IDialogReference Dialog { get; private set; } = null!;

        public int Saves { get; private set; }

        public static async Task<Lab> OpenAsync()
        {
            var app = new SlowApp();
            var host = new HomePortFactory
            {
                TestServices = services =>
                {
                    services.AddSingleton(new DockFetchSettings(TimeSpan.FromMinutes(5), (_, _) => app));
                    services.AddScoped<NavigationManager, PageNavigation>();
                    services.AddScoped<Microsoft.JSInterop.IJSRuntime, QuietScripts>();
                },
            };
            var user = await host.AddUserAsync("look-admin", GroupLevels.Admin);
            using var client = await host.SignedInClientAsync(user);
            string? session = null;
            await host.UpdateAsync(async db => session = await db.Sessions.Where(s => s.UserId == user.Id).Select(s => s.Id).SingleAsync(Ct));
            var lab = new Lab(host, host.Services.CreateAsyncScope(), app);
            await lab.ShowAsync(Sessions.CreatePrincipal(user.Id, user.Username, GroupLevels.Admin, session!));
            return lab;
        }

        private async Task ShowAsync(ClaimsPrincipal admin)
        {
            await _renderer.RenderAsync(Task.FromResult(new AuthenticationState(admin)));
            await OnPageAsync(async () => Dialog = await _scope.ServiceProvider.GetRequiredService<IDialogService>().ShowAsync<TabDialog>("Add tab", new DialogParameters<TabDialog>
            {
                { d => d.Tab, Tab },
                { d => d.IsNew, true },
                { d => d.IsAdmin, true },
                { d => d.Address, new HomePort.Web.Gate.Proxy.AppAddressState() },
                { d => d.Save, () => { Saves++; return Task.FromResult(false); } },
            }));
            await App.Asked.Task.WaitAsync(Patient, Ct);
        }

        public Task OnPageAsync(Action work) => _renderer.Dispatcher.InvokeAsync(work);

        public Task OnPageAsync(Func<Task> work) => _renderer.Dispatcher.InvokeAsync(work);

        /// <summary>Presses "Add tab"; the task in the answer ends when the press has been dealt with.</summary>
        public async Task<Task> AddAsync()
        {
            var save = typeof(TabDialog).GetMethod("SaveAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Task? adding = null;
            await OnPageAsync(() => { adding = (Task)save.Invoke(Dialog.Dialog, null)!; });
            Assert.False(adding!.IsCompleted);
            return adding;
        }

        public async Task TypeAddressAsync(string address)
        {
            await OnPageAsync(() =>
            {
                typeof(TabDialog).GetMethod("SetUrl", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Dialog.Dialog, [address]);
                typeof(ComponentBase).GetMethod("StateHasChanged", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Dialog.Dialog, null);
            });
            await App.Asked.Task.WaitAsync(Patient, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            App.Answer.TrySetResult();
#pragma warning disable BL0006
            await _renderer.DisposeAsync();
#pragma warning restore BL0006
            await _scope.DisposeAsync();
            await _host.DisposeAsync();
        }
    }

    /// <summary>Doesn't answer until told to, and notices when nobody waits for it any more.</summary>
    private sealed class SlowApp : HttpMessageHandler
    {
        /// <summary>What it serves as its Dock manifest; without one it answers 404.</summary>
        public string? Manifest { get; set; }

        public TaskCompletionSource Asked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Answer { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource GivenUp { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The next look is at an app that can't be docked, and has to be answered anew.</summary>
        public void Again() => (Manifest, Asked, Answer) =
            (null, new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.TrySetResult();
            try
            {
                await Answer.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                GivenUp.TrySetResult();
                throw;
            }

            return Manifest is { } manifest
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(manifest, System.Text.Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        }
    }

    private sealed class PageNavigation : NavigationManager
    {
        public PageNavigation() => Initialize("https://homepage.example.test/", "https://homepage.example.test/admin/tabs");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).ToString();

        protected override void SetNavigationLockState(bool value)
        {
        }
    }

#pragma warning disable BL0016 // The fake browser itself, not a call into one.
    private sealed class QuietScripts : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }
#pragma warning restore BL0016

#pragma warning disable BL0006 // A renderer of its own, so dialogs open and close as in a browser.
    private sealed class PageRenderer : Renderer
    {
        public PageRenderer(IServiceProvider services)
            : base(services, NullLoggerFactory.Instance) =>
            ElementReferenceContext = new WebElementReferenceContext(services.GetRequiredService<Microsoft.JSInterop.IJSRuntime>());

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task RenderAsync(Task<AuthenticationState> caller) => Dispatcher.InvokeAsync(() =>
            RenderRootComponentAsync(AssignRootComponentId(InstantiateComponent(typeof(CascadingValue<Task<AuthenticationState>>))), ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Value"] = caller,
                ["ChildContent"] = (RenderFragment)(builder =>
                {
                    builder.OpenComponent<MudPopoverProvider>(0);
                    builder.CloseComponent();
                    builder.OpenComponent<MudDialogProvider>(1);
                    builder.CloseComponent();
                }),
            })));

        protected override void HandleException(Exception exception) => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
    }
#pragma warning restore BL0006
}
