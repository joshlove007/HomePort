using HomePort.Web.Components.Admin;
using OwnWaters.UI.Theme;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using MudBlazor;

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
    }
}
