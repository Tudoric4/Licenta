using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Licenta.Core.Users;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>One account in the list of the Users page, with its texts in the current language.</summary>
public sealed class UserItemViewModel : ObservableObject
{
    private readonly UserSummary _user;
    private readonly ILocalizer _localizer;

    public UserItemViewModel(UserSummary user, bool isCurrentUser, ILocalizer localizer)
    {
        _user = user ?? throw new ArgumentNullException(nameof(user));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        IsCurrentUser = isCurrentUser;
    }

    public int UserId => _user.UserId;

    public string Username => _user.Username;

    public bool IsActive => _user.IsActive;

    public bool IsPaused => _user.PausedFor is not null;

    /// <summary>True for the administrator who is looking at the list.</summary>
    public bool IsCurrentUser { get; }

    public string DisplayName => IsCurrentUser ? _localizer.Format(TextKeys.UsersYou, _user.Username) : _user.Username;

    public string RoleText => _localizer[TextKeys.ForRole(_user.Role)];

    public string StatusText
    {
        get
        {
            if (!_user.IsActive)
            {
                return _localizer[TextKeys.UsersStatusDisabled];
            }

            return _user.PausedFor is { } pause
                ? _localizer.Format(TextKeys.UsersStatusPaused, Math.Max(1, (int)Math.Ceiling(pause.TotalMinutes)))
                : _localizer[TextKeys.UsersStatusActive];
        }
    }

    public string CreatedText => FormatTime(_user.CreatedAtUtc);

    public string LastLoginText => _user.LastLoginAtUtc is { } time ? FormatTime(time) : _localizer[TextKeys.CommonNever];

    /// <summary>Re-reads every text after the language changed.</summary>
    public void RefreshTexts() => OnPropertyChanged(string.Empty);

    private string FormatTime(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("g", _localizer.Culture);
}

/// <summary>
/// The Users page (administrators only): list, create, disable or enable, reset a password,
/// end a login pause. Passwords are never stored here: the view hands them to the methods and
/// clears its inputs afterwards. Every operation is authorized by the database.
/// </summary>
public sealed partial class UsersViewModel : PageViewModel
{
    private readonly IUserAdminService _users;
    private readonly IAuthService _auth;
    private readonly IDialogService _dialogs;
    private readonly ISessionGuard _guard;
    private readonly ViewScope _scope;
    private readonly ILogger<UsersViewModel> _logger;
    private readonly int? _currentUserId;

    public UsersViewModel(
        IUserAdminService users,
        IAuthService auth,
        ISessionContext session,
        IDialogService dialogs,
        ISessionGuard guard,
        ILocalizer localizer,
        ViewScope scope,
        ILogger<UsersViewModel> logger)
        : base(localizer)
    {
        ArgumentNullException.ThrowIfNull(session);
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _currentUserId = session.CurrentUser?.UserId;

        NewUsername = string.Empty;
        NewRole = Role.Operator;
        Roles =
        [
            new(Role.Operator, Localizer[TextKeys.RoleOperator]),
            new(Role.Admin, Localizer[TextKeys.RoleAdmin]),
        ];
    }

    public override AppPage Page => AppPage.Users;

    public ObservableCollection<UserItemViewModel> Users { get; } = [];

    /// <summary>Roles offered for a new account, with their names in the current language.</summary>
    public IReadOnlyList<Choice<Role>> Roles { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleActiveText))]
    [NotifyCanExecuteChangedFor(nameof(ToggleActiveCommand), nameof(OpenResetFormCommand), nameof(UnlockCommand))]
    public partial UserItemViewModel? SelectedUser { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(
        nameof(RefreshCommand),
        nameof(OpenCreateFormCommand),
        nameof(ToggleActiveCommand),
        nameof(OpenResetFormCommand),
        nameof(UnlockCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>What the last successful operation did.</summary>
    [ObservableProperty]
    public partial string? InfoMessage { get; private set; }

    [ObservableProperty]
    public partial bool IsCreateFormOpen { get; private set; }

    [ObservableProperty]
    public partial string NewUsername { get; set; }

    [ObservableProperty]
    public partial Role NewRole { get; set; }

    /// <summary>The account whose password is being reset; null when that form is closed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResetFormOpen), nameof(ResetTitle))]
    public partial UserItemViewModel? ResetTarget { get; private set; }

    public bool IsResetFormOpen => ResetTarget is not null;

    public string ResetTitle => ResetTarget is { } target ? Localizer.Format(TextKeys.UsersResetTitle, target.Username) : string.Empty;

    /// <summary>"Disable" or "Enable", depending on the selected account.</summary>
    public string ToggleActiveText => Localizer[SelectedUser is { IsActive: false } ? TextKeys.UsersEnable : TextKeys.UsersDisable];

    public override Task OnNavigatedToAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        return ReloadAsync();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public Task RefreshAsync()
    {
        ErrorMessage = null;
        InfoMessage = null;
        return ReloadAsync();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    public void OpenCreateForm()
    {
        ResetTarget = null;
        ErrorMessage = null;
        InfoMessage = null;
        NewUsername = string.Empty;
        NewRole = Role.Operator;
        IsCreateFormOpen = true;
    }

    [RelayCommand]
    public void CloseForms()
    {
        IsCreateFormOpen = false;
        ResetTarget = null;
        ErrorMessage = null;
    }

    /// <summary>Returns true when the account was created.</summary>
    public async Task<bool> CreateUserAsync(string password, string confirmation)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(confirmation);
        if (IsBusy || !IsCreateFormOpen)
        {
            return false;
        }

        InfoMessage = null;
        var username = NewUsername.Trim();
        if (!CheckPasswordPair(password, confirmation, username.Length == 0))
        {
            return false;
        }

        var role = NewRole;
        var created = false;
        await RunAsync(nameof(CreateUserAsync), async token =>
        {
            var status = await _auth.CreateUserAsync(username, password, role, token);
            switch (status)
            {
                case CreateUserStatus.Created:
                    created = true;
                    IsCreateFormOpen = false;
                    NewUsername = string.Empty;
                    await ReloadCoreAsync(token);
                    InfoMessage = Localizer.Format(TextKeys.UsersMessageCreated, username);
                    break;
                case CreateUserStatus.InvalidUsername:
                    ErrorMessage = Localizer[TextKeys.ValidationInvalidUsername];
                    break;
                case CreateUserStatus.InvalidPassword:
                    ErrorMessage = Localizer[TextKeys.ValidationInvalidPassword];
                    break;
                case CreateUserStatus.UsernameTaken:
                    ErrorMessage = Localizer[TextKeys.UsersErrorUsernameTaken];
                    break;
                case CreateUserStatus.NotAuthorized:
                    await HandleNotAuthorizedAsync(token);
                    break;
                default:
                    _logger.UiUnexpectedStatus(nameof(CreateUserAsync), status.ToString());
                    ErrorMessage = Localizer[TextKeys.ErrorGeneric];
                    break;
            }
        });
        return created;
    }

    [RelayCommand(CanExecute = nameof(CanChangeSelectedAccount))]
    public async Task ToggleActiveAsync()
    {
        if (!CanChangeSelectedAccount() || SelectedUser is not { } target)
        {
            return;
        }

        ErrorMessage = null;
        InfoMessage = null;
        var activate = !target.IsActive;

        await RunAsync(nameof(ToggleActiveAsync), async token =>
        {
            // Disabling signs the person out at once, so it is confirmed first; enabling is harmless.
            if (!activate && !await _dialogs.ConfirmAsync(
                    Localizer[TextKeys.UsersDisableConfirmTitle],
                    Localizer.Format(TextKeys.UsersDisableConfirmMessage, target.Username),
                    Localizer[TextKeys.UsersDisable],
                    Localizer[TextKeys.CommonCancel],
                    token))
            {
                return;
            }

            var status = await _users.SetActiveAsync(target.UserId, activate, token);
            await ShowOutcomeAsync(
                status,
                Localizer.Format(activate ? TextKeys.UsersMessageEnabled : TextKeys.UsersMessageDisabled, target.Username),
                token);
        });
    }

    [RelayCommand(CanExecute = nameof(CanChangeSelectedAccount))]
    public void OpenResetForm()
    {
        if (!CanChangeSelectedAccount())
        {
            return;
        }

        IsCreateFormOpen = false;
        ErrorMessage = null;
        InfoMessage = null;
        ResetTarget = SelectedUser;
    }

    /// <summary>Returns true when the password was changed.</summary>
    public async Task<bool> ResetPasswordAsync(string password, string confirmation)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(confirmation);
        if (IsBusy || ResetTarget is not { } target)
        {
            return false;
        }

        InfoMessage = null;
        if (!CheckPasswordPair(password, confirmation, otherFieldEmpty: false))
        {
            return false;
        }

        var done = false;
        await RunAsync(nameof(ResetPasswordAsync), async token =>
        {
            var status = await _users.ResetPasswordAsync(target.UserId, target.Username, password, token);
            if (status == UserAdminStatus.InvalidPassword)
            {
                ErrorMessage = Localizer[TextKeys.ValidationInvalidPassword];
                return;
            }

            ResetTarget = null;
            done = status == UserAdminStatus.Done;
            await ShowOutcomeAsync(status, Localizer.Format(TextKeys.UsersMessagePasswordReset, target.Username), token);
        });
        return done;
    }

    [RelayCommand(CanExecute = nameof(CanUnlock))]
    public async Task UnlockAsync()
    {
        if (!CanUnlock() || SelectedUser is not { } target)
        {
            return;
        }

        ErrorMessage = null;
        InfoMessage = null;
        await RunAsync(nameof(UnlockAsync), async token =>
        {
            var status = await _users.UnlockAsync(target.UserId, token);
            await ShowOutcomeAsync(status, Localizer.Format(TextKeys.UsersMessageUnlocked, target.Username), token);
        });
    }

    protected override void OnUiLanguageChanged()
    {
        foreach (var role in Roles)
        {
            role.Name = Localizer[TextKeys.ForRole(role.Value)];
        }

        foreach (var user in Users)
        {
            user.RefreshTexts();
        }

        OnPropertyChanged(nameof(ToggleActiveText));
        OnPropertyChanged(nameof(ResetTitle));

        // Messages already on screen were built in the previous language.
        ErrorMessage = null;
        InfoMessage = null;
    }

    private bool IsIdle() => !IsBusy;

    private bool CanChangeSelectedAccount() => !IsBusy && SelectedUser is { IsCurrentUser: false };

    private bool CanUnlock() => !IsBusy && SelectedUser is { IsPaused: true, IsCurrentUser: false };

    private bool CheckPasswordPair(string password, string confirmation, bool otherFieldEmpty)
    {
        if (otherFieldEmpty || password.Length == 0 || confirmation.Length == 0)
        {
            ErrorMessage = Localizer[TextKeys.ValidationEmptyFields];
            return false;
        }

        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            ErrorMessage = Localizer[TextKeys.ValidationPasswordsDoNotMatch];
            return false;
        }

        ErrorMessage = null;
        return true;
    }

    private Task ReloadAsync() => RunAsync(nameof(ReloadAsync), ReloadCoreAsync);

    private async Task ReloadCoreAsync(CancellationToken token)
    {
        var result = await _users.ListAsync(token);
        if (!result.Authorized)
        {
            Users.Clear();
            SelectedUser = null;
            ResetTarget = null;
            await HandleNotAuthorizedAsync(token);
            return;
        }

        var selectedId = SelectedUser?.UserId;
        var resetId = ResetTarget?.UserId;

        Users.Clear();
        UserItemViewModel? selected = null;
        UserItemViewModel? reset = null;
        foreach (var user in result.Users)
        {
            var item = new UserItemViewModel(user, user.UserId == _currentUserId, Localizer);
            Users.Add(item);
            if (user.UserId == selectedId)
            {
                selected = item;
            }

            if (user.UserId == resetId)
            {
                reset = item;
            }
        }

        SelectedUser = selected;
        ResetTarget = reset;
    }

    private async Task ShowOutcomeAsync(UserAdminStatus status, string doneMessage, CancellationToken token)
    {
        switch (status)
        {
            case UserAdminStatus.Done:
                await ReloadCoreAsync(token);
                InfoMessage = doneMessage;
                break;
            case UserAdminStatus.NotAuthorized:
                await HandleNotAuthorizedAsync(token);
                break;
            case UserAdminStatus.NotFound:
                await ReloadCoreAsync(token);
                ErrorMessage = Localizer[TextKeys.UsersErrorNotFound];
                break;
            case UserAdminStatus.OwnAccount:
                ErrorMessage = Localizer[TextKeys.UsersErrorOwnAccount];
                break;
            default:
                _logger.UiUnexpectedStatus(nameof(ShowOutcomeAsync), status.ToString());
                ErrorMessage = Localizer[TextKeys.ErrorGeneric];
                break;
        }
    }

    private async Task HandleNotAuthorizedAsync(CancellationToken token)
    {
        ErrorMessage = Localizer[TextKeys.ErrorNotAuthorized];

        // If the session has ended, this takes the user back to the login screen.
        await _guard.VerifySessionAsync(token);
    }

    /// <summary>Runs one operation with the busy flag set; database errors become a generic message.</summary>
    private async Task RunAsync(string operation, Func<CancellationToken, Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await action(_scope.Token);
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(operation, ex);
            ErrorMessage = Localizer[TextKeys.ErrorDatabase];
        }
        catch (OperationCanceledException)
        {
            // The window was closed while the call was running.
        }
        finally
        {
            IsBusy = false;
        }
    }
}
