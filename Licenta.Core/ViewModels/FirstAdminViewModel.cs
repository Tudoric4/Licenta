using CommunityToolkit.Mvvm.ComponentModel;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Ui;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.ViewModels;

/// <summary>Shown on the first run, when the database has no accounts yet.</summary>
public sealed partial class FirstAdminViewModel : ObservableObject
{
    private readonly IAuthService _auth;
    private readonly IAppNavigator _navigator;
    private readonly ILocalizer _localizer;
    private readonly ViewScope _scope;
    private readonly ILogger<FirstAdminViewModel> _logger;

    public FirstAdminViewModel(IAuthService auth, IAppNavigator navigator, ILocalizer localizer, ViewScope scope, ILogger<FirstAdminViewModel> logger)
    {
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _scope = scope ?? throw new ArgumentNullException(nameof(scope));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Username = string.Empty;
    }

    [ObservableProperty]
    public partial string Username { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; private set; }

    /// <summary>The input to focus after a failed attempt.</summary>
    public FormField FocusField { get; private set; } = FormField.Username;

    /// <summary>Returns true when the screen was left (administrator created, or accounts already exist).</summary>
    public async Task<bool> CreateAsync(string password, string confirmation)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(confirmation);
        if (IsBusy)
        {
            return false;
        }

        var username = Username.Trim();
        if (username.Length == 0 || password.Length == 0 || confirmation.Length == 0)
        {
            ErrorMessage = _localizer[TextKeys.ValidationEmptyFields];
            FocusField = username.Length == 0 ? FormField.Username : FormField.Password;
            return false;
        }

        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            ErrorMessage = _localizer[TextKeys.ValidationPasswordsDoNotMatch];
            FocusField = FormField.Password;
            return false;
        }

        IsBusy = true;
        ErrorMessage = null;
        FocusField = FormField.Password;
        try
        {
            var status = await _auth.CreateFirstAdminAsync(username, password, _scope.Token);
            switch (status)
            {
                case CreateUserStatus.Created:
                    _navigator.ShowLogin(LoginNotice.AdministratorCreated);
                    return true;
                case CreateUserStatus.AlreadyInitialized:
                    _navigator.ShowLogin(LoginNotice.AlreadyInitialized);
                    return true;
                case CreateUserStatus.InvalidUsername:
                    ErrorMessage = _localizer[TextKeys.ValidationInvalidUsername];
                    FocusField = FormField.Username;
                    return false;
                case CreateUserStatus.InvalidPassword:
                    ErrorMessage = _localizer[TextKeys.ValidationInvalidPassword];
                    return false;
                default:
                    _logger.UiUnexpectedStatus(nameof(CreateAsync), status.ToString());
                    ErrorMessage = _localizer[TextKeys.ErrorGeneric];
                    return false;
            }
        }
        catch (DataAccessException ex)
        {
            _logger.UiDatabaseError(nameof(CreateAsync), ex);
            ErrorMessage = _localizer[TextKeys.ErrorDatabase];
            return false;
        }
        catch (OperationCanceledException)
        {
            // The screen was closed while the call was running.
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
