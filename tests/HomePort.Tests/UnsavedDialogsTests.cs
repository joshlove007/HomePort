using HomePort.Web.Components.Admin;
using HomePort.Web.Components.Layout;
using HomePort.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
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
        var levels = HomePortTheme.Theme.ZIndex;

        Assert.InRange(levels.Popover, levels.AppBar + 1, levels.Dialog - 1);
    }

    [Fact]
    public async Task A_drop_zone_for_several_files_hands_them_all_on()
    {
        var got = new List<int>();
#pragma warning disable BL0005 // Set like the renderer would, to call the change handler directly.
        var zone = new DropZone
        {
            Id = "images",
            What = "images",
            Multiple = true,
            OnChange = EventCallback.Factory.Create<InputFileChangeEventArgs>(new object(), e => got.Add(e.FileCount)),
        };
#pragma warning restore BL0005

        await zone.ChangedAsync(new InputFileChangeEventArgs([new Picture(), new Picture()]));
        await zone.ChangedAsync(new InputFileChangeEventArgs([]));

        Assert.Equal([2], got);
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

    private sealed class Picture : IBrowserFile
    {
        public string Name => "a.png";

        public DateTimeOffset LastModified => default;

        public long Size => 1;

        public string ContentType => "image/png";

        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => Stream.Null;
    }
}
