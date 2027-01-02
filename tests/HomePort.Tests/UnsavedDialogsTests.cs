using HomePort.Web.Admin;
using HomePort.Web.Auth;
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

    /// <summary>A double-click or a held Enter: the clicks come one after the other, each before the window covers the button.</summary>
    [Fact]
    public async Task The_same_editor_opens_once_however_often_its_asked_for()
    {
        var lab = new Lab();
        var first = await lab.EditAsync<UserDialog>("Edit robin", 2);
        for (var i = 0; i < 7; i++)
        {
            Assert.True((await (await lab.EditAsync<UserDialog>("Edit robin", 2)).Result)!.Canceled);
        }

        Assert.Same(first, Assert.Single(lab.Questions));
        Assert.False(first.Result.IsCompleted);

        // Once it's closed, the next click opens it again.
        first.Close();
        await lab.EditAsync<UserDialog>("Edit robin", 2);
        Assert.Equal(2, lab.Questions.Count);
    }

    /// <summary>Also when both have the same title, such as "Reset password" or two bookmarks with one name.</summary>
    [Theory]
    [InlineData(false, "Edit alex")]
    [InlineData(true, "Edit alex")]
    [InlineData(false, "Edit robin")]
    [InlineData(true, "Edit robin")]
    public async Task Of_two_people_the_last_one_clicked_stays_unless_the_first_has_edits(bool edited, string title)
    {
        var lab = new Lab();
        var robin = await lab.EditAsync<PasswordDialog>("Edit robin", 2);
        robin.InjectDialog(new Editor { HasUnsavedEdits = edited });

        var alex = await lab.EditAsync<PasswordDialog>(title, 3);

        Assert.Equal(!edited, robin.Result.IsCompleted);
        Assert.Equal(edited, alex.Result.IsCompleted);
        Assert.Equal(edited ? 1 : 2, lab.Questions.Count);
    }

    /// <summary>Otherwise a yes would count for each time it was asked.</summary>
    [Fact]
    public async Task A_question_asked_again_counts_as_cancelled_and_the_first_still_gets_its_answer()
    {
        var lab = new Lab();
        var first = UserConfirmDialog.AskAsync(lab.Dialogs, new("Delete robin", "Delete robin?", "Delete"));

        Assert.False(await UserConfirmDialog.AskAsync(lab.Dialogs, new("Delete robin", "Delete robin?", "Delete")));
        Assert.False(await UserConfirmDialog.AskAsync(lab.Dialogs, new("Delete alex", "Delete alex?", "Delete")));
        Assert.False(first.IsCompleted);

        Assert.Single(lab.Questions).Close(DialogResult.Ok(true));
        Assert.True(await first);
    }

    [Fact]
    public async Task The_same_message_box_opens_once_and_another_question_still_comes()
    {
        var lab = new Lab();
        var first = lab.Dialogs.ShowMessageBoxAsync("Discard changes", "Close without saving?", yesText: "Discard");

        Assert.Null(await lab.Dialogs.ShowMessageBoxAsync("Discard changes", "Close without saving?", yesText: "Discard"));
        Assert.Single(lab.Questions);
        _ = lab.Dialogs.ShowMessageBoxAsync("Install the plugin?", "It restarts.", yesText: "Install");
        Assert.Equal(2, lab.Questions.Count);

        lab.Questions[0].Close(DialogResult.Ok(true));
        Assert.True(await first);
    }

    [Fact]
    public async Task A_question_over_an_editor_still_opens()
    {
        var lab = new Lab();
        var editor = await lab.ShowAsync<UserDialog>("Edit robin");

        var answer = UserConfirmDialog.AskAsync(lab.Dialogs, new("Give admin rights?", "Sure?", "Confirm"));

        Assert.Equal(2, lab.Questions.Count);
        Assert.False(answer.IsCompleted);
        Assert.False(editor.Result.IsCompleted);
    }

    [Fact]
    public async Task What_was_open_on_another_page_keeps_nothing_closed()
    {
        var lab = new Lab();
        await lab.ShowAsync<NameIconDialog>("Add category");

        lab.Navigation.NavigateTo("/admin/groups");
        await lab.ShowAsync<NameIconDialog>("Add category");

        Assert.Equal(2, lab.Questions.Count);
    }

    /// <summary>Two switches flipped in a row: one box, and each change then goes on by itself.</summary>
    [Fact]
    public async Task Two_changes_that_ask_who_you_are_share_one_box()
    {
        var lab = new Lab();
        var confirmed = false;
        var tries = 0;
        Task<AdminError?> Change() => ConfirmBox.RunAsync(lab.Dialogs, () =>
        {
            tries++;
            return Task.FromResult(confirmed ? null : new AdminError(401, "Confirm it's you.") { Ask = new(ConfirmGroup.SignIn, ConfirmNeed.Any) });
        });

        var (one, two) = (Change(), Change());
        var box = Assert.Single(lab.Questions);
        confirmed = true;
        box.Close(DialogResult.Ok(true));

        Assert.Null(await one);
        Assert.Null(await two);
        Assert.Equal(4, tries);
        Assert.Single(lab.Questions);
    }

    /// <summary>
    /// Two clicks on a link are two navigations, and the second one ends the first: only its answer still leads anywhere. The
    /// question came with the first.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_link_clicked_twice_on_a_page_with_changes_asks_once_and_Discard_goes_there(bool discard)
    {
        var lab = new Lab();
        await using var services = new ServiceCollection().AddLogging().AddMudServices()
            .AddSingleton<IJSRuntime, NoBrowser>().AddSingleton<NavigationManager>(lab.Navigation).AddSingleton(lab.Dialogs).BuildServiceProvider();
        using var renderer = new AdminFormsTests.LiveRenderer(services);
        await renderer.RenderAsync<UnsavedChangesBar>(new Dictionary<string, object?> { [nameof(UnsavedChangesBar.OtherUnsaved)] = true });
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var (one, two) = (lab.Navigation.ClickAsync("/admin"), lab.Navigation.ClickAsync("/admin"));
            var question = Assert.Single(lab.Questions);
            Assert.False(two.IsCompleted);
            question.Close(discard ? DialogResult.Ok(true) : DialogResult.Cancel());

            Assert.False(await one.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Equal(discard, await two.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.EndsWith(discard ? "/admin" : "/admin/tabs", lab.Navigation.Uri, StringComparison.Ordinal);
        });
    }

    /// <summary>Escape and a link in the same dialog, both before the question covers it.</summary>
    [Fact]
    public async Task Closing_an_editor_and_a_link_in_it_share_the_question()
    {
        var lab = new Lab();
        var held = new Editor { HasUnsavedEdits = true };
        var editor = lab.Open(held);
        Assert.False(editor.Dismiss(DialogResult.Cancel()));

        var left = UnsavedDialogs.MayLeaveAsync(lab.Dialogs, held, new LocationChangingContext { TargetLocation = "/admin/tabs?edit=7", IsNavigationIntercepted = true });
        Assert.Single(lab.Questions).Close(DialogResult.Ok(true));

        Assert.True(await left);
        Assert.True(editor.Result.IsCompleted);
    }

    [Fact]
    public async Task An_editor_that_couldnt_open_doesnt_keep_the_next_one_closed()
    {
        var lab = new Lab { Broken = new InvalidOperationException("No room") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => lab.EditAsync<UserDialog>("Edit robin", 2));
        Assert.Empty(lab.Questions);

        lab.Broken = null;
        var again = await lab.EditAsync<UserDialog>("Edit robin", 2);
        Assert.Same(again, Assert.Single(lab.Questions));
        Assert.False(again.Result.IsCompleted);
    }

    /// <summary>The save goes on when its window makes way: it was already asked for, and it says by itself how it went.</summary>
    [Fact]
    public async Task A_save_that_ends_after_its_editor_closed_leaves_the_next_one_open()
    {
        var lab = new Lab();
        var robin = await lab.EditAsync<UserDialog>("Edit robin", 2);
        var alex = await lab.EditAsync<UserDialog>("Edit alex", 3);

        robin.Close(DialogResult.Ok(true));

        Assert.False(alex.Result.IsCompleted);
        Assert.True((await (await lab.EditAsync<UserDialog>("Edit alex", 3)).Result)!.Canceled);
        Assert.Equal(2, lab.Questions.Count);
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
                if (Broken is { } broken)
                {
                    throw broken;
                }

                Questions.Add(question);
                question.RenderCompleteTaskCompletionSource.TrySetResult(true);
                return Task.CompletedTask;
            };
            _dialogs.OnDialogCloseRequested += (dialog, result) => dialog.Dismiss(result);
        }

        public TestNavigation Navigation { get; } = new();

        public IDialogService Dialogs => _dialogs;

        public List<IDialogReference> Questions { get; } = [];

        public Task<IDialogReference> ShowAsync<T>(string title)
            where T : IComponent => Dialogs.ShowAsync<T>(title, new DialogParameters(), new DialogOptions());

        public Task<IDialogReference> EditAsync<T>(string title, int? id)
            where T : IComponent, IUnsavedEdits => Dialogs.ShowAsync<T>(title, new EditorParameters<T>(id), new DialogOptions());

        /// <summary>Stands in for a provider that can't show anything.</summary>
        public Exception? Broken { get; set; }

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

        protected override void SetNavigationLockState(bool value)
        {
        }

        /// <summary>As a browser's click on a link, which the page may stop; true when it led there.</summary>
        public async Task<bool> ClickAsync(string uri)
        {
            if (!await NotifyLocationChangingAsync(ToAbsoluteUri(uri).ToString(), null, isNavigationIntercepted: true))
            {
                return false;
            }

            Go(uri);
            return true;
        }
    }
}
