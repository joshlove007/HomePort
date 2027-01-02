using HomePort.Data;
using HomePort.Web.Admin;
using HomePort.Web.Auth;
using HomePort.Web.Hosting;
using HomePort.Web.Icons;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using MudBlazor;

namespace HomePort.Web.Components.Admin;

/// <summary>How somebody stands now, next to who they were when their admin page was opened.</summary>
internal enum AdminStanding
{
    /// <summary>Signed in, with the level the page was opened with.</summary>
    AsOpened,

    /// <summary>Still an Admin or Co-Admin, but the other one: what's on the page was read for the level they had.</summary>
    Changed,

    /// <summary>Signed out, or no longer a co-admin.</summary>
    Gone,
}

/// <summary>
/// Base for the admin editor pages. An interactive page lives as long as its connection, so each load or change gets
/// its own database scope instead of one long-lived context, and every change re-reads the caller from the database
/// first, so a demotion or sign-out elsewhere applies at once.
/// </summary>
public abstract class AdminPage : ComponentBase
{
    [Inject]
    private protected IServiceScopeFactory Scopes { get; set; } = default!;

    [Inject]
    private protected TimeProvider Time { get; set; } = default!;

    [Inject]
    private protected ISnackbar Snackbar { get; set; } = default!;

    [Inject]
    private protected IDialogService Dialogs { get; set; } = default!;

    [Inject]
    private protected AdminChanges Changes { get; set; } = default!;

    [Inject]
    private NavigationManager SignInNavigation { get; set; } = default!;

    [Inject]
    private IJSRuntime JSRuntime { get; set; } = default!;

    private PageFocus? _focus;

    /// <summary>Focus for forms that open in place (into the form, back to its button); moved after each render.</summary>
    private protected PageFocus Focus => _focus ??= new PageFocus(JSRuntime);

    [CascadingParameter]
    private Task<AuthenticationState> AuthenticationState { get; set; } = default!;

    /// <summary>Who opened the page. Changes use a fresh copy, see <see cref="ChangeAsync"/>.</summary>
    private protected CurrentUser Caller { get; private set; } = CurrentUser.Guest;

    /// <summary>The same caller with all their claims, for code that reads them from a request's <c>User</c>.</summary>
    private protected System.Security.Claims.ClaimsPrincipal CallerPrincipal { get; private set; } = new();

    protected override async Task OnInitializedAsync()
    {
        CallerPrincipal = (await AuthenticationState).User;
        Caller = CurrentUser.From(CallerPrincipal);
        // AdminGate said so just before, and shows what to do if not. Here too, as a page may be used without it.
        if (await IsStillAdminAsync())
        {
            await LoadAsync();
        }
    }

    protected override Task OnAfterRenderAsync(bool firstRender) => _focus?.ApplyAsync() ?? Task.CompletedTask;

    /// <summary>Reads what the page shows. Called on open and after every successful change.</summary>
    private protected abstract Task LoadAsync();

    /// <summary>
    /// For pages whose lists save as soon as a switch is flipped or a row dropped: a refused change reads the page again,
    /// so it shows what is saved. Not for forms, which would lose what was typed. A caller who may no longer administer
    /// gets nothing new: the page goes back to what it last read (<see cref="ShowLastRead"/>).
    /// </summary>
    private protected virtual bool ReloadsWhenRefused => false;

    /// <summary>The reload after a refused change, for pages that have something typed to keep.</summary>
    private protected virtual Task ReloadRefusedAsync() => LoadAsync();

    /// <summary>
    /// Puts rows moved on screen, but not saved, back where the last read had them, without reading anything. Lists are
    /// refilled, not replaced: a drop container's Refresh sorts the list it was last given. A row that can move between
    /// zones comes back as a copy: when the drop ends, after this, the container forgets where the dropped one belongs in
    /// the zone it came from and puts it last.
    /// </summary>
    private protected virtual void ShowLastRead()
    {
    }

    /// <summary>
    /// How many changes were refused. As the <c>@key</c> of a control that saves at once, it makes a new control after a
    /// refusal: the old one keeps showing what was picked, since its value never changed.
    /// </summary>
    private protected int Refusals { get; private set; }

    private protected async Task<T> ReadAsync<T>(Func<HomePortDb, Task<T>> read)
    {
        await using var scope = Scopes.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<HomePortDb>());
    }

    /// <summary>
    /// Runs a change as the caller (as they are in the database now) in one transaction (see <see cref="AdminWrite"/>),
    /// shows its error or <paramref name="success"/>, reloads the page's data and draws the page again (a dialog's Save
    /// isn't one of the page's own events, so Blazor wouldn't). Returns the error, or null when it worked.
    /// </summary>
    private protected Task<AdminError?> ChangeAsync(Func<HomePortDb, CurrentUser, Task<AdminError?>> change, string success) =>
        ChangeInScopeAsync((services, caller) => change(services.GetRequiredService<HomePortDb>(), caller), success);

    /// <summary>
    /// <see cref="ChangeAsync"/> for changes that need more of the scope than the database (<c>SecretStore</c>,
    /// <c>SettingsStore</c>); they share its database, so the same transaction covers them. When it asks the person to confirm
    /// it's them, <see cref="ConfirmBox"/> does, and <paramref name="change"/> runs again from the start.
    /// </summary>
    private protected async Task<AdminError?> ChangeInScopeAsync(Func<IServiceProvider, CurrentUser, Task<AdminError?>> change, string success)
    {
        var error = await ConfirmBox.RunAsync(Dialogs, () => RunAsCallerAsync(Scopes, Caller, Time, change));
        if (error is not null)
        {
            await ShowRefusalAsync(error);
        }

        return await FinishAsync(error, success);
    }

    /// <summary>
    /// <see cref="ChangeInScopeAsync"/> for a change that calls <see cref="AdminCall.ConfirmAsync"/>, once or more, when it asks
    /// the person to confirm it's them; the box then says <paramref name="message"/> too. <paramref name="reset"/> runs before
    /// each try, for what a refused one left behind.
    /// </summary>
    private protected async Task<AdminError?> ChangeConfirmedAsync(string message, Func<AdminCall, Task<AdminError?>> change, string success, Action? reset = null)
    {
        var error = await ConfirmBox.RunAsync(Dialogs, () =>
        {
            reset?.Invoke();
            return RunAsCallerAsync(Scopes, Caller, Time, (services, caller) =>
                change(AdminCall.ForPage(services, caller) with { Confirmation = new Confirmation(null) }));
        }, message);
        if (error is not null)
        {
            await ShowRefusalAsync(error);
        }

        return await FinishAsync(error, success);
    }

    private async Task<AdminError?> FinishAsync(AdminError? error, string success)
    {
        if (error is null)
        {
            Snackbar.Add(success, Severity.Success);
            Changes.Raise(this);
            switch (await StandingAsync())
            {
                case AdminStanding.AsOpened:
                    await LoadAsync();
                    break;
                case AdminStanding.Changed:
                    ShowChanged();
                    break;
            }
        }
        else
        {
            await ShowSavedAsync();
        }

        await InvokeAsync(StateHasChanged);
        return error;
    }

    /// <summary>After a change that wasn't saved: makes the controls that save at once again, showing what is saved.</summary>
    private protected async Task ShowSavedAsync()
    {
        Refusals++;
        if (ReloadsWhenRefused)
        {
            if (await IsStillAdminAsync())
            {
                await ReloadRefusedAsync();
            }
            else
            {
                ShowLastRead();
            }
        }

        await InvokeAsync(StateHasChanged);
    }

    /// <summary>
    /// Reads the page again because something changed elsewhere, not because of the caller. Somebody who may no longer
    /// administer, or whose level is another than when the page was opened, gets nothing new.
    /// </summary>
    private protected async Task ReloadIfAdminAsync()
    {
        if (await IsStillAdminAsync())
        {
            await LoadAsync();
            StateHasChanged();
        }
    }

    /// <summary>
    /// Before something is opened on a page that may have been open for a while: whether the caller may still administer at
    /// the level the page was opened with, as the database says now. Otherwise they're told what to do.
    /// </summary>
    private protected async Task<bool> MayOpenAsync()
    {
        if (await IsStillAdminAsync())
        {
            return true;
        }

        await ShowRefusalAsync(AdminError.NotAuthorized);
        return false;
    }

    private int _picks;
    private bool _watchesLeaving;

    /// <summary>
    /// Called at the click (or link) that is to open a window, before anything is read for it. Ask the answer right before
    /// showing the window, with no await in between: false when something else was picked since, or the page was left.
    /// </summary>
    private protected Func<bool> Pick()
    {
        var (pick, page) = (++_picks, Path(SignInNavigation.Uri));
        if (!_watchesLeaving)
        {
            _watchesLeaving = true;
            SignInNavigation.LocationChanged += Left;
        }

        return () => pick == _picks;

        // Counts as a pick too: coming back makes a new page, and this one is still waiting for its answer.
        void Left(object? sender, LocationChangedEventArgs change)
        {
            if (Path(change.Location) != page)
            {
                _picks++;
                _watchesLeaving = false;
                SignInNavigation.LocationChanged -= Left;
            }
        }

        static string Path(string address) => new Uri(address).AbsolutePath;
    }

    private Task<AdminStanding> StandingAsync() => StandingAsync(Scopes, Caller, Time);

    /// <summary>Whether somebody who opened an admin page as <paramref name="opened"/> may still use it, as the database says now.</summary>
    internal static async Task<AdminStanding> StandingAsync(IServiceScopeFactory scopes, CurrentUser opened, TimeProvider time)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        var now = time.GetUtcNow().UtcDateTime;
        return GroupLevels.Allows(opened.GroupId, GroupLevels.CoAdmin) &&
            await SessionRevalidation.FindAsOpenedAsync(db, opened, now, CancellationToken.None) is not null ? AdminStanding.AsOpened
            : await ResolveCallerAsync(db, opened, now, CancellationToken.None) is not null ? AdminStanding.Changed
            : AdminStanding.Gone;
    }

    private async Task<bool> IsStillAdminAsync() => await StandingAsync() == AdminStanding.AsOpened;

    /// <summary>Shows why a change was refused; when that's because the caller is signed out or has another level, with the way on.</summary>
    private protected async Task ShowRefusalAsync(AdminError error)
    {
        // Any "not allowed": some pages (backups) have their own wording for it.
        var standing = error.Status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden ? await StandingAsync() : AdminStanding.AsOpened;
        if (standing == AdminStanding.AsOpened)
        {
            Snackbar.Add(error.Message, Severity.Error);
            return;
        }

        if (standing == AdminStanding.Changed)
        {
            ShowChanged();
            return;
        }

        Snackbar.Add(SignedOutMessage, Severity.Error, options =>
        {
            options.RequireInteraction = true;
            options.Action = "Sign in again";
            options.OnClick = _ =>
            {
                SignInNavigation.NavigateTo(AuthSetup.SignInUrl(SignInNavigation), forceLoad: true);
                return Task.CompletedTask;
            };
        });
    }

    private void ShowChanged() => Snackbar.Add(ChangedMessage, Severity.Warning, options =>
    {
        options.RequireInteraction = true;
        options.Action = "Reload";
        options.OnClick = _ =>
        {
            SignInNavigation.NavigateTo(SignInNavigation.Uri, forceLoad: true);
            return Task.CompletedTask;
        };
    });

    /// <summary>For an Admin who was made a Co-Admin while the page was open, or the other way around.</summary>
    internal const string ChangedMessage = "Your level has changed since this page was opened. Reload the page to go on.";

    /// <summary>For a session that ended and for a caller who is no longer a co-admin.</summary>
    internal const string SignedOutMessage = "Nothing was changed: you're no longer signed in as an admin.";

    /// <summary>
    /// What every change on an admin page goes through: a fresh scope, one write transaction, and the caller re-read
    /// (<see cref="ResolveCallerAsync"/>) before <paramref name="change"/> runs with them as they are now.
    /// </summary>
    internal static async Task<AdminError?> RunAsCallerAsync(
        IServiceScopeFactory scopes, CurrentUser caller, TimeProvider time, Func<IServiceProvider, CurrentUser, Task<AdminError?>> change)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HomePortDb>();
        return await AdminWrite.RunAsync(db, async () =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (await ResolveCallerAsync(db, caller, now, CancellationToken.None) is not { } current)
            {
                return AdminError.NotAuthorized;
            }

            RepairWatch.NoteCaller(db, current, now, null);

            // Working on an admin page counts as using the session, like any other request. Noted only, never awaited.
            if (current.SessionId is { } sessionId)
            {
                scope.ServiceProvider.GetService<SessionTouches>()?.Touch(sessionId, null, now);
            }

            return await change(scope.ServiceProvider, current);
        }, CancellationToken.None);
    }

    /// <summary>Asks before something that can't be undone; the confirming button is the red one (UserConfirmDialog).</summary>
    private protected Task<bool> ConfirmAsync(string title, string message, string yes = "Delete")
    {
        _ = Pick();
        return UserConfirmDialog.AskAsync(Dialogs, new UserConfirmation(title, message, yes));
    }

    /// <summary>
    /// The caller as they are now, or null when their session was revoked or expired, they were locked or disabled, or
    /// they're no longer a co-admin. A page stays open for as long as its connection, so this runs before every change.
    /// </summary>
    internal static async Task<CurrentUser?> ResolveCallerAsync(HomePortDb db, CurrentUser caller, DateTime now, CancellationToken cancellationToken)
    {
        if (caller.SessionId is not { } sessionId ||
            await Sessions.FindActiveAsync(db, sessionId, now, cancellationToken) is not { } session ||
            session.UserId != caller.Id ||
            !GroupLevels.Allows(session.GroupId, GroupLevels.CoAdmin))
        {
            return null;
        }

        return caller with { Username = session.Username, GroupId = session.GroupId };
    }

    /// <summary>
    /// Stores an uploaded icon (see <see cref="IconFiles.SaveAsync"/>), but only after the same session and level check
    /// every change gets, so nothing is written for a caller who may no longer administer.
    /// </summary>
    internal static async Task<(string? Reference, AdminError? Error)> UploadIconAsync(
        HomePortDb db, CurrentUser caller, DateTime now, HomePortOptions options, Stream upload, CancellationToken cancellationToken)
    {
        if (await ResolveCallerAsync(db, caller, now, cancellationToken) is null)
        {
            return (null, AdminError.NotAuthorized);
        }

        return await IconFiles.SaveAsync(options, upload, cancellationToken) is { } reference
            ? (reference, null)
            : (null, new AdminError(StatusCodes.Status422UnprocessableEntity, "Upload a PNG, JPEG, GIF, WebP or ICO image of at most 1 MB."));
    }
}
