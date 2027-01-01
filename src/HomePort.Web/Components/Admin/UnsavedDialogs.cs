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
/// </summary>
internal sealed class UnsavedDialogs(NavigationManager navigation) : DialogService
{
    public override IDialogReference CreateReference() => new Reference(this, navigation);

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

    private sealed class Reference(UnsavedDialogs dialogs, NavigationManager navigation) : DialogReference(Guid.NewGuid(), dialogs)
    {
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
