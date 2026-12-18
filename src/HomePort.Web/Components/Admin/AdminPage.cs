using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using MudBlazor;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// Base for the admin editor pages. An interactive page lives as long as its connection, so each load or change gets
/// its own database scope instead of one long-lived context, and every change re-reads the caller from the database
/// first, so a demotion or sign-out elsewhere applies at once.
/// </summary>
public abstract class AdminPage : ComponentBase
{
    [Inject]
    private IServiceScopeFactory Scopes { get; set; } = default!;

    [Inject]
    private protected TimeProvider Time { get; set; } = default!;

    [Inject]
    private protected ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private protected IDialogService Dialogs { get; set; } = default!;

    [CascadingParameter]
    private Task<AuthenticationState> AuthenticationState { get; set; } = default!;

    /// <summary>Who opened the page. Changes use a fresh copy, see <see cref="ChangeAsync"/>.</summary>
    private protected CurrentUser Caller { get; private set; } = CurrentUser.Guest;

    protected override async Task OnInitializedAsync()
    {
        Caller = CurrentUser.From((await AuthenticationState).User);
        await LoadAsync();
    }

    /// <summary>Reads what the page shows. Called on open and after every successful change.</summary>
    private protected abstract Task LoadAsync();

    private protected async Task<T> ReadAsync<T>(Func<HomePortDb, Task<T>> read)
    {
        await using var scope = Scopes.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }

    /// <summary>
    /// Runs a change as the caller (as they are in the database now), shows its error or <paramref name="success"/>,
    /// and reloads the page's data. Returns the error, or null when it worked.
    /// </summary>
    private protected async Task<AdminError?> ChangeAsync(Func<HomePortDb, CurrentUser, Task<AdminError?>> change, string success)
    {
        AdminError? error;
        await using (var scope = Scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
            var caller = await RefreshCallerAsync(db);
            error = caller is null ? AdminError.NotAuthorized : await change(db, caller);
        }

        if (error is null)
        {
            Snackbar.Add(success, Severity.Success);
            await LoadAsync();
        }
        else
        {
            Snackbar.Add(error.Message, Severity.Error);
        }

        return error;
    }

    /// <summary>Asks before something that can't be undone.</summary>
    private protected async Task<bool> ConfirmAsync(string title, string message, string yes = "Delete") =>
        await Dialogs.ShowMessageBoxAsync(title, message, yesText: yes, cancelText: "Cancel") == true;

    private async Task<CurrentUser?> RefreshCallerAsync(HomePortDb db)
    {
        if (Caller.Id is not { } id)
        {
            return null;
        }

        var user = await db.Users.FindAsync(id);
        return user is null || user.Disabled || user.Locked || !GroupLevels.Allows(user.GroupId, GroupLevels.CoAdmin)
            ? null
            : Caller with { Username = user.Username, GroupId = user.GroupId };
    }
}
