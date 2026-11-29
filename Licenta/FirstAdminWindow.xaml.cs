using System.Diagnostics.CodeAnalysis;
using System.Windows;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Resources;
using Microsoft.Extensions.Logging;

namespace Licenta;

/// <summary>Shown on the first run, when the database has no users yet.</summary>
[SuppressMessage("Design", "CA1001", Justification = "The token source is disposed in OnClosed.")]
public partial class FirstAdminWindow : Window
{
    private readonly IAuthService _auth;
    private readonly WindowNavigator _navigator;
    private readonly ILogger<FirstAdminWindow> _logger;
    private readonly CancellationTokenSource _closing = new();
    private bool _busy;
    private bool _leaving;

    public FirstAdminWindow(IAuthService auth, WindowNavigator navigator, ILogger<FirstAdminWindow> logger)
    {
        _auth = auth;
        _navigator = navigator;
        _logger = logger;
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    private async void BtnCreate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await CreateAsync();
        }
        catch (OperationCanceledException)
        {
            // The window was closed while the call was running.
        }
        catch (Exception ex)
        {
            LogUnexpectedError(ex);
            if (!_closing.IsCancellationRequested && !_leaving)
            {
                SetBusy(false);
                ShowError(Texts.Get("Error_Generic"));
            }
        }
    }

    private async Task CreateAsync()
    {
        if (_busy)
        {
            return;
        }

        string username = txtUser.Text.Trim();
        string password = txtPass.Password;
        string confirm = txtConfirm.Password;

        if (username.Length == 0 || password.Length == 0 || confirm.Length == 0)
        {
            ShowError(Texts.Get("FirstAdmin_EmptyFields"));
            return;
        }

        if (!string.Equals(password, confirm, StringComparison.Ordinal))
        {
            ShowError(Texts.Get("FirstAdmin_PasswordsDoNotMatch"));
            txtPass.Clear();
            txtConfirm.Clear();
            txtPass.Focus();
            return;
        }

        SetBusy(true);
        CreateUserStatus? status = null;
        try
        {
            status = await _auth.CreateFirstAdminAsync(username, password, _closing.Token);
        }
        catch (DataAccessException ex)
        {
            LogDatabaseError(ex);
            ShowError(Texts.Get("Error_Database"));
        }
        finally
        {
            if (!_closing.IsCancellationRequested)
            {
                txtPass.Clear();
                txtConfirm.Clear();
            }
        }

        if (_closing.IsCancellationRequested)
        {
            return;
        }

        switch (status)
        {
            case CreateUserStatus.Created:
                _leaving = true;
                _navigator.Show<LoginWindow>();
                return;
            case CreateUserStatus.AlreadyInitialized:
                _leaving = true;
                Dialogs.ShowInfo("FirstAdmin_AlreadyInitialized", this);
                _navigator.Show<LoginWindow>();
                return;
            case CreateUserStatus.InvalidUsername:
                ShowError(Texts.Get("FirstAdmin_InvalidUsername"));
                break;
            case CreateUserStatus.InvalidPassword:
                ShowError(Texts.Get("FirstAdmin_InvalidPassword"));
                break;
            case null:
                // Already reported (database error).
                break;
            default:
                LogUnexpectedStatus(status);
                ShowError(Texts.Get("Error_Generic"));
                break;
        }

        SetBusy(false);
        (status == CreateUserStatus.InvalidUsername ? (UIElement)txtUser : txtPass).Focus();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        if (busy)
        {
            lblError.Visibility = Visibility.Collapsed;
        }

        txtUser.IsEnabled = !busy;
        txtPass.IsEnabled = !busy;
        txtConfirm.IsEnabled = !busy;
        btnCreate.IsEnabled = !busy;
        busyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowError(string message)
    {
        if (_leaving || !IsLoaded)
        {
            return;
        }

        lblError.Text = message;
        lblError.Visibility = Visibility.Visible;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected error while creating the first administrator")]
    private partial void LogUnexpectedError(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Creating the first administrator failed: database error")]
    private partial void LogDatabaseError(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected status {Status} while creating the first administrator")]
    private partial void LogUnexpectedStatus(CreateUserStatus? status);
}
