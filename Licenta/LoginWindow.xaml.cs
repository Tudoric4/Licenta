using System.Diagnostics.CodeAnalysis;
using System.Windows;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Resources;
using Microsoft.Extensions.Logging;

namespace Licenta;

[SuppressMessage("Design", "CA1001", Justification = "The token source is disposed in OnClosed.")]
public partial class LoginWindow : Window
{
    private readonly IAuthService _auth;
    private readonly WindowNavigator _navigator;
    private readonly ILogger<LoginWindow> _logger;
    private readonly CancellationTokenSource _closing = new();
    private bool _busy;
    private bool _leaving;

    public LoginWindow(IAuthService auth, WindowNavigator navigator, ILogger<LoginWindow> logger)
    {
        _auth = auth;
        _navigator = navigator;
        _logger = logger;
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        // Cancels a login that is still in flight; its continuation sees the cancellation and stops.
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    private async void BtnLogin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SignInAsync();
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

    private async Task SignInAsync()
    {
        if (_busy)
        {
            return;
        }

        string username = txtUser.Text.Trim();
        string password = txtPass.Password;
        if (username.Length == 0 || password.Length == 0)
        {
            ShowError(Texts.Get("Login_EmptyFields"));
            (username.Length == 0 ? (UIElement)txtUser : txtPass).Focus();
            return;
        }

        SetBusy(true);
        LoginResult? result = null;
        try
        {
            result = await _auth.LoginAsync(username, password, _closing.Token);
        }
        catch (DataAccessException ex)
        {
            LogDatabaseError(ex);
            ShowError(Texts.Get("Error_Database"));
        }
        finally
        {
            // After an await the window may already be closed (the cancellation then surfaces as an exception).
            if (!_closing.IsCancellationRequested)
            {
                txtPass.Clear();
            }
        }

        if (_closing.IsCancellationRequested)
        {
            await SignOutOrphanedSessionAsync(result);
            return;
        }

        if (result is { Status: LoginStatus.Success, User: not null })
        {
            _leaving = true;
            _navigator.Show<MainWindow>();
            return;
        }

        if (result is not null)
        {
            ShowError(DescribeFailure(result));
        }

        SetBusy(false);
        (txtUser.Text.Trim().Length == 0 ? (UIElement)txtUser : txtPass).Focus();
    }

    /// <summary>If the window closed just as the login succeeded, end the session instead of leaving it open.</summary>
    private async Task SignOutOrphanedSessionAsync(LoginResult? result)
    {
        if (result?.Status != LoginStatus.Success)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _auth.LogoutAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            LogOrphanLogoutFailed(ex);
        }
    }

    private static string DescribeFailure(LoginResult result)
    {
        if (result.Status != LoginStatus.Throttled)
        {
            // Same text whether or not the user exists.
            return Texts.Get("Login_InvalidCredentials");
        }

        if (result.RetryAfter is not { } wait || wait <= TimeSpan.Zero)
        {
            return Texts.Get("Login_ThrottledGeneric");
        }

        if (wait.TotalSeconds < 60)
        {
            return Texts.Format("Login_ThrottledSeconds", (int)Math.Ceiling(wait.TotalSeconds));
        }

        return Texts.Format("Login_ThrottledMinutes", (int)Math.Ceiling(wait.TotalMinutes));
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
        btnLogin.IsEnabled = !busy;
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Unexpected error during sign-in")]
    private partial void LogUnexpectedError(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sign-in failed: database error")]
    private partial void LogDatabaseError(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not end a session after the login window closed")]
    private partial void LogOrphanLogoutFailed(Exception ex);
}
