using HomePort.Web.Components.Admin;
using OwnWaters.UI.Theme;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;

namespace HomePort.Tests;

/// <summary>Closing an editor dialog that holds edits asks first (UnsavedDialogs), however it's closed.</summary>
public sealed class UnsavedDialogsTests
{
    [Fact]
    public void A_dialog_without_edits_and_a_dialog_that_isnt_an_editor_just_close()
    {
        var lab = new Lab();

        Assert.True(lab.Open(new Editor()).Dismiss(DialogResult.Cancel()));
        Assert.True(lab.Open(new object()).Dismiss(DialogResult.Cancel()));
        Assert.Empty(lab.Questions);
    }

    [Fact]
    public async Task Cancelling_edits_asks_once_and_keep_editing_keeps_the_dialog()
    {
        var lab = new Lab();
        var editor = lab.Open(new Editor { HasUnsavedEdits = true });

        Assert.False(editor.Dismiss(DialogResult.Cancel()));
        Assert.False(editor.Dismiss(DialogResult.Cancel()));
        var question = Assert.Single(lab.Questions);

        Assert.True(question.Dismiss(DialogResult.Cancel()));
        Assert.False(editor.Result.IsCompleted);

        // Asked again the next time.
        Assert.False(editor.Dismiss(DialogResult.Cancel()));
        Assert.Equal(2, lab.Questions.Count);

        Assert.True(lab.Questions[1].Dismiss(DialogResult.Ok(true)));
        Assert.True((await editor.Result.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))!.Canceled);
    }

    [Fact]
    public async Task A_save_that_ends_while_the_question_is_open_closes_both()
    {
        var lab = new Lab();
        var editor = lab.Open(new Editor { HasUnsavedEdits = true });
        Assert.False(editor.Dismiss(DialogResult.Cancel()));

        Assert.True(editor.Dismiss(DialogResult.Ok(true)));

        Assert.False((await editor.Result)!.Canceled);
        Assert.True(Assert.Single(lab.Questions).Result.IsCompleted);
    }

    [Fact]
    public void Leaving_the_page_closes_the_dialog_without_asking()
    {
        var lab = new Lab();
        var editor = lab.Open(new Editor { HasUnsavedEdits = true });

        lab.Navigation.NavigateTo("/admin/users");

        Assert.True(editor.Dismiss(DialogResult.Cancel()));
        Assert.Empty(lab.Questions);
    }

    [Theory]
    [InlineData(true, true, false, true, 1)]
    [InlineData(true, true, true, false, 1)]
    [InlineData(true, false, false, true, 0)]
    [InlineData(false, true, false, true, 0)]
    public async Task A_link_inside_the_dialog_asks_before_edits_go_and_Back_doesnt(bool link, bool edited, bool keep, bool leaves, int questions)
    {
        var lab = new Lab();
        var context = new LocationChangingContext { TargetLocation = "/admin/tabs?edit=7&pair=again", IsNavigationIntercepted = link };

        var left = UnsavedDialogs.MayLeaveAsync(lab.Dialogs, new Editor { HasUnsavedEdits = edited }, context);
        Assert.Equal(questions, lab.Questions.Count);
        lab.Questions.ForEach(question => question.Dismiss(keep ? DialogResult.Cancel() : DialogResult.Ok(true)));

        Assert.Equal(leaves, await left);
    }

    /// <summary>
    /// By itself MudBlazor only closes dialogs when another page opens, and a link such as Ctrl+K's ?person=12 stays on its own:
    /// the next person's window would open over the last one's.
    /// </summary>
    [Fact]
    public async Task A_link_to_something_else_on_the_same_page_closes_what_is_open()
    {
        var navigation = new TestNavigation();
        var dialogs = new UnsavedDialogs(navigation);
        await using var services = new ServiceCollection().AddLogging().AddMudServices()
            .AddSingleton<IJSRuntime, NoBrowser>().AddSingleton<NavigationManager>(navigation).AddSingleton<IDialogService>(dialogs).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        IDialogReference? open = null;
        dialogs.DialogInstanceAddedAsync += dialog =>
        {
            open = dialog;
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            return Task.CompletedTask;
        };

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<MudDialogProvider>();
            // The first one always closes everything, so this is about the second.
            navigation.Go("/admin/tabs?edit=1");
            var answer = UserConfirmDialog.AskAsync(dialogs, new UserConfirmation("Delete?", "Delete this?", "Delete"));
            Assert.False(open!.Result.IsCompleted);

            navigation.Go("/admin/tabs?edit=2");

            Assert.False(await answer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        });
    }

    /// <summary>"Reset two-factor sign-in?" about one person goes when another is opened, but not while it's working.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_question_that_asks_who_you_are_closes_for_such_a_link_once_it_isnt_working(bool working, bool worked)
    {
        var navigation = new TestNavigation();
        var dialogs = new UnsavedDialogs(navigation);
        await using var services = new ServiceCollection().AddLogging().AddMudServices()
            .AddSingleton<IJSRuntime, NoBrowser>().AddSingleton<NavigationManager>(navigation).AddSingleton<IDialogService>(dialogs).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        IDialogReference? open = null;
        dialogs.DialogInstanceAddedAsync += dialog =>
        {
            open = dialog;
            dialog.RenderCompleteTaskCompletionSource.TrySetResult(true);
            return Task.CompletedTask;
        };

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<MudDialogProvider>();
            navigation.Go("/admin/users?person=1");
            var work = new TaskCompletionSource<bool>();
            var answer = ConfirmYouDialog.AskAsync(dialogs, "Reset?", "Reset this?", "Reset", () => work.Task);
            var saving = working ? Assert.IsType<ConfirmYouDialog>(open!.Dialog).SaveAsync() : Task.CompletedTask;

            navigation.Go("/admin/users?person=2");
            Assert.Equal(!working, open!.Result.IsCompleted);
            work.SetResult(worked);
            await saving;

            Assert.Equal(worked, await answer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        });
    }

    [Theory]
    [InlineData("_password")]
    [InlineData("_confirm")]
    public void A_typed_password_is_an_edit(string field)
    {
        var dialog = new PasswordDialog();
        Assert.False(((IUnsavedEdits)dialog).HasUnsavedEdits);

        typeof(PasswordDialog).GetField(field, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(dialog, "x");

        Assert.True(((IUnsavedEdits)dialog).HasUnsavedEdits);
    }

    [Theory]
    [InlineData("UsersPage.razor")]
    [InlineData("TabsPage.razor")]
    public void Every_dialog_of_a_page_that_links_open_something_on_closes_for_such_a_link(string page)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(folder!.FullName, "src", "HomePort.Web")))
        {
            folder = folder.Parent;
        }

        var pages = Path.Combine(folder.FullName, "src", "HomePort.Web", "Components", "Admin");
        var source = File.ReadAllLines(Path.Combine(pages, page));
        var options = source.Where(line => line.Contains("new DialogOptions", StringComparison.Ordinal)).ToList();
        // And one that's typed in asks before such a link takes that away.
        foreach (var dialog in source.SelectMany(line => System.Text.RegularExpressions.Regex.Matches(line, @"ShowAsync<(\w+)>")).Select(m => m.Groups[1].Value))
        {
            var markup = File.ReadAllText(Path.Combine(pages, dialog + ".razor"));
            if (markup.Contains("<MudTextField", StringComparison.Ordinal))
            {
                Assert.Contains("@implements IUnsavedEdits", markup, StringComparison.Ordinal);
                Assert.Contains("<NavigationLock OnBeforeInternalNavigation=\"LeavingAsync\" />", markup, StringComparison.Ordinal);
            }
        }

        Assert.NotEmpty(options);
        Assert.All(options, line => Assert.Contains("CloseOnNavigation = true", line, StringComparison.Ordinal));
    }

    private sealed class NoBrowser : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => default;
    }

    [Fact]
    public void An_optional_field_typed_in_and_emptied_again_is_no_edit()
    {
        var form = new Fields();
        var dialog = new FormSnapshot(emptyIsNull: true);
        var page = new FormSnapshot();
        dialog.Take(form);
        page.Take(form);

        form.Text = string.Empty;
        Assert.False(dialog.IsDirty(form));
        Assert.True(page.IsDirty(form));

        form.Text = " ";
        Assert.True(dialog.IsDirty(form));
    }

    private sealed class Fields
    {
        public string? Text { get; set; }
    }

    [Fact]
    public void Calendars_and_lists_lie_over_the_header_and_under_dialogs()
    {
        var levels = OwnWatersTheme.Theme.ZIndex;

        Assert.InRange(levels.Popover, levels.AppBar + 1, levels.Dialog - 1);
    }

    private sealed class Editor : IUnsavedEdits
    {
        public bool HasUnsavedEdits { get; init; }
    }

    /// <summary>Stands in for MudDialogProvider: shows what's opened and closes what asks to be closed.</summary>
    private sealed class Lab
    {
        private readonly UnsavedDialogs _dialogs;

        public Lab()
        {
            _dialogs = new UnsavedDialogs(Navigation);
            _dialogs.DialogInstanceAddedAsync += question =>
            {
                Questions.Add(question);
                question.RenderCompleteTaskCompletionSource.TrySetResult(true);
                return Task.CompletedTask;
            };
            _dialogs.OnDialogCloseRequested += (dialog, result) => dialog.Dismiss(result);
        }

        public TestNavigation Navigation { get; } = new();

        public IDialogService Dialogs => _dialogs;

        public List<IDialogReference> Questions { get; } = [];

        public IDialogReference Open(object dialog)
        {
            var reference = _dialogs.CreateReference();
            reference.InjectDialog(dialog);
            return reference;
        }
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/admin/tabs");

        protected override void NavigateToCore(string uri, NavigationOptions options) => Uri = ToAbsoluteUri(uri).ToString();

        public void Go(string uri)
        {
            NavigateTo(uri);
            NotifyLocationChanged(isInterceptedLink: true);
        }
    }
}
