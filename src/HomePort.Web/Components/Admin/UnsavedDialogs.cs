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
/// The parameters of an editor, with the id of what it edits (null for a new one). Two people or bookmarks can have the same
/// title, and a name can change, so the id is what tells <see cref="UnsavedDialogs"/> whether it's the same one again.
/// </summary>
internal sealed class EditorParameters<T>(int? about) : DialogParameters<T>, IEditorParameters
    where T : IComponent, IUnsavedEdits
{
    public int? About => about;
}

internal interface IEditorParameters
{
    int? About { get; }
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
    private Asked? _opening;

    /// <summary>What a dialog is about: an editor's item, or the question's words.</summary>
    private sealed record Asked(Type Kind, object? About);

    public override IDialogReference CreateReference()
    {
        var reference = new Reference(this, navigation, _opening);
        if (_opening is not null)
        {
            _open.Add(reference);
        }

        return reference;
    }

    // MudBlazor's own can't be overridden, so the ways HomePort opens dialogs are its interface's again. Its other overloads
    // don't come past here.
    Task<IDialogReference> IDialogService.ShowAsync<TComponent>(string? title, DialogParameters parameters, DialogOptions? options) =>
        ShowOnceAsync(
            new Asked(typeof(TComponent), parameters is IEditorParameters editor ? editor.About
                : typeof(TComponent) == typeof(MudMessageBox) ? (title, parameters.TryGet<string>(nameof(MudMessageBox.Message))) : title),
            () => base.ShowAsync<TComponent>(title, parameters, options));

    async Task<bool?> IDialogService.ShowMessageBoxAsync(string? title, string message, string yesText, string? noText, string? cancelText, DialogOptions? options)
    {
        var parameters = new DialogParameters<MudMessageBox>
        {
            { box => box.Title, title },
            { box => box.Message, message },
            { box => box.YesText, yesText },
            { box => box.NoText, noText },
            { box => box.CancelText, cancelText },
        };
        var box = await ((IDialogService)this).ShowAsync<MudMessageBox>(title, parameters, options);
        return await box.Result is { Canceled: false, Data: bool yes } ? yes : null;
    }

    private async Task<IDialogReference> ShowOnceAsync(Asked asked, Func<Task<IDialogReference>> show)
    {
        if (InsteadOf(asked) is { } instead)
        {
            return instead;
        }

        Task<IDialogReference> showing;
        Reference? opened;
        _opening = asked;
        var before = _open.Count;
        try
        {
            showing = show();
        }
        finally
        {
            _opening = null;
            opened = _open.Count > before ? _open[^1] : null;
        }

        try
        {
            return await showing;
        }
        catch when (opened is not null)
        {
            // Nothing is on screen, so it mustn't keep the next one from opening.
            _open.Remove(opened);
            throw;
        }
    }

    /// <summary>
    /// What to answer with when a dialog of this kind is open on this page, or null to open the new one. An editor without
    /// edits makes way for another one of its kind, like SHIP's window. Otherwise the one that's open stays, and the new one
    /// counts as cancelled: whoever asked goes on after a yes, so one yes for two would delete, restart or install twice.
    /// Only where that does no harm do both get the same answer.
    /// </summary>
    private Reference? InsteadOf(Asked asked)
    {
        _open.RemoveAll(dialog => !dialog.IsOpen);
        // A message box is for any question, so only the same question counts there.
        if (_open.Find(dialog => dialog.Asked!.Kind == asked.Kind && (asked.Kind != typeof(MudMessageBox) || dialog.Asked == asked)) is not { } open)
        {
            return null;
        }

        // "Confirm it's you": each change tries again after the answer, and asks for itself if it still has to. "Discard?": of two
        // clicks on a link only the last still leads anywhere, and that isn't the one that opened the question.
        if (asked.Kind == typeof(ConfirmBox) || asked.About is (DiscardTitle, _))
        {
            return open;
        }

        if (open.Asked != asked && open.MakesWay)
        {
            _open.Remove(open);
            open.Close(DialogResult.Cancel());
            return null;
        }

        var ignored = new Reference(this, navigation, asked);
        ignored.Dismiss(DialogResult.Cancel());
        return ignored;
    }

    private const string DiscardTitle = "Discard unsaved changes?";

    /// <summary>Asks before unsaved changes go; true for Discard. However often it's asked while it's open, everybody gets the one answer.</summary>
    public static async Task<bool> MayDiscardAsync(IDialogService dialogs, string message) =>
        await dialogs.ShowMessageBoxAsync(DiscardTitle, message, yesText: "Discard", cancelText: "Keep editing") == true;

    private static Task<IDialogReference> AskToDiscardAsync(IDialogService dialogs, string message) => dialogs.ShowAsync<MudMessageBox>(
        DiscardTitle,
        new DialogParameters<MudMessageBox>
        {
            { box => box.Title, DiscardTitle },
            { box => box.Message, message },
            { box => box.YesText, "Discard" },
            { box => box.CancelText, "Keep editing" },
        },
        new DialogOptions());

    private const string InDialog = "You changed something here without saving.";

    /// <summary>
    /// For a link inside an editor dialog, such as a docked card's "Pair again": with unsaved edits it asks, and Keep
    /// editing stays. True when the dialog may go. Back isn't asked about: the page under the dialog goes with it.
    /// </summary>
    public static async Task<bool> MayLeaveAsync(IDialogService dialogs, IUnsavedEdits editor, LocationChangingContext context)
    {
        if (context.IsNavigationIntercepted && editor.HasUnsavedEdits && !await MayDiscardAsync(dialogs, InDialog))
        {
            context.PreventNavigation();
            return false;
        }

        return true;
    }

    private sealed class Reference(UnsavedDialogs dialogs, NavigationManager navigation, Asked? asked) : DialogReference(Guid.NewGuid(), dialogs)
    {
        public Asked? Asked => asked;

        // Another page has nothing under this dialog any more, whether or not it was closed.
        public bool IsOpen => !Result.IsCompleted && Path(navigation) == _page;

        public bool MakesWay => typeof(IUnsavedEdits).IsAssignableFrom(asked?.Kind) && Dialog is not IUnsavedEdits { HasUnsavedEdits: true };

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
                _question = await AskToDiscardAsync(dialogs, InDialog);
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
