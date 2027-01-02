using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using MudBlazor;

namespace HomePort.Web.Components.Admin;

/// <summary>An editor dialog that says whether it holds edits, so <see cref="UnsavedDialogs"/> asks before they're lost.</summary>
internal interface IUnsavedEdits
{
    bool HasUnsavedEdits { get; }

    /// <summary>The person wants to close the dialog, before they're asked anything: a save that's still waiting for something gives up.</summary>
    void Closing()
    {
    }
}

/// <summary>
/// MudBlazor's dialogs, except that Escape, the X, Cancel or a click beside a dialog with unsaved edits
/// (<see cref="IUnsavedEdits"/>) first asks whether to discard them, like <see cref="UnsavedChangesBar"/> does for a page.
/// And only one of each kind is open at a time: a double-click or a held Enter gets here again before the first one covers
/// the button.
/// </summary>
internal sealed class UnsavedDialogs(NavigationManager navigation) : DialogService, IDialogService
{
    private readonly List<Reference> _open = [];
    private (Type Kind, string? Title)? _opening;

    public override IDialogReference CreateReference()
    {
        var reference = new Reference(this, navigation, _opening?.Kind, _opening?.Title);
        if (_opening is not null)
        {
            _open.Add(reference);
        }

        return reference;
    }

    // MudBlazor's own can't be overridden, so the ways HomePort opens dialogs are its interface's again. Its other overloads
    // don't come past here.
    Task<IDialogReference> IDialogService.ShowAsync<TComponent>(string? title, DialogParameters parameters, DialogOptions? options) =>
        InsteadOf(typeof(TComponent), title) is { } instead
            ? Task.FromResult<IDialogReference>(instead)
            : OpenAsync(typeof(TComponent), title, () => base.ShowAsync<TComponent>(title, parameters, options));

    Task<bool?> IDialogService.ShowMessageBoxAsync(string? title, string message, string yesText, string? noText, string? cancelText, DialogOptions? options) =>
        InsteadOf(typeof(MudMessageBox), title) is not null
            ? Task.FromResult<bool?>(null)
            : OpenAsync(typeof(MudMessageBox), title, () => base.ShowMessageBoxAsync(title, message, yesText, noText, cancelText, options));

    private T OpenAsync<T>(Type kind, string? title, Func<T> show)
    {
        _opening = (kind, title);
        try
        {
            return show();
        }
        finally
        {
            _opening = null;
        }
    }

    /// <summary>
    /// What to answer with when a dialog of this kind is open on this page, or null to open the new one. The same one again
    /// counts as cancelled, and so does a question over another one. An editor without edits makes way for the one that was
    /// picked last, like SHIP's window.
    /// </summary>
    private Reference? InsteadOf(Type kind, string? title)
    {
        _open.RemoveAll(dialog => !dialog.IsOpen);
        // A message box is for any question, so only the same question counts there.
        if (_open.Find(dialog => dialog.Kind == kind && (kind != typeof(MudMessageBox) || dialog.Title == title)) is not { } open)
        {
            return null;
        }

        if (kind == typeof(ConfirmBox))
        {
            // Two changes that wait for the same person: each tries again after the answer, and asks for itself if it still has to.
            return open;
        }

        if (open.Title != title && open.MakesWay)
        {
            _open.Remove(open);
            open.Close(DialogResult.Cancel());
            return null;
        }

        var ignored = new Reference(this, navigation, kind, title);
        ignored.Dismiss(DialogResult.Cancel());
        return ignored;
    }

    private const string Title = "Discard unsaved changes?";

    private static DialogParameters<MudMessageBox> Question() => new()
    {
        { box => box.Title, Title },
        { box => box.Message, "You changed something here without saving." },
        { box => box.YesText, "Discard" },
        { box => box.CancelText, "Keep editing" },
    };

    /// <summary>
    /// For a link inside an editor dialog, such as a docked card's "Pair again": with unsaved edits it asks, and Keep
    /// editing stays. True when the dialog may go. Back isn't asked about: the page under the dialog goes with it.
    /// </summary>
    public static async Task<bool> MayLeaveAsync(IDialogService dialogs, IUnsavedEdits editor, LocationChangingContext context)
    {
        if (context.IsNavigationIntercepted && editor.HasUnsavedEdits)
        {
            var question = await dialogs.ShowAsync<MudMessageBox>(Title, Question());
            if (await question.Result is not { Canceled: false })
            {
                context.PreventNavigation();
                return false;
            }
        }

        return true;
    }

    private sealed class Reference(UnsavedDialogs dialogs, NavigationManager navigation, Type? kind, string? title) : DialogReference(Guid.NewGuid(), dialogs)
    {
        public Type? Kind => kind;

        public string? Title => title;

        // Another page has nothing under this dialog any more, whether or not it was closed.
        public bool IsOpen => !Result.IsCompleted && Path(navigation) == _page;

        public bool MakesWay => typeof(IUnsavedEdits).IsAssignableFrom(kind) && Dialog is not IUnsavedEdits { HasUnsavedEdits: true };

        private readonly string _page = Path(navigation);
        private bool _discard;
        private bool _asking;
        private IDialogReference? _question;

        // False keeps the dialog open. The page under it changing (Back) closes it whatever it holds: there's nothing left to save to.
        public override bool Dismiss(DialogResult? result)
        {
            if (result is { Canceled: true } && Dialog is IUnsavedEdits editor)
            {
                editor.Closing();
            }

            if (result is { Canceled: true } && !_discard && Dialog is IUnsavedEdits { HasUnsavedEdits: true } && Path(navigation) == _page)
            {
                _ = AskAsync();
                return false;
            }

            // A save that finished while the question was open answers it.
            _discard = true;
            _question?.Close(DialogResult.Cancel());
            return base.Dismiss(result);
        }

        private async Task AskAsync()
        {
            if (_asking)
            {
                return;
            }

            _asking = true;
            try
            {
                _question = await dialogs.ShowAsync<MudMessageBox>(Title, Question());
                if (await _question.Result is { Canceled: false } && !_discard)
                {
                    _discard = true;
                    Close(DialogResult.Cancel());
                }
            }
            finally
            {
                _question = null;
                _asking = false;
            }
        }

        private static string Path(NavigationManager navigation) => new Uri(navigation.Uri).AbsolutePath.TrimEnd('/');
    }
}
