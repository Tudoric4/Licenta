using System.ComponentModel;
using System.Windows;
using Licenta.Core.Auth;
using Licenta.Resources;
using Microsoft.Extensions.Logging;

namespace Licenta;

/// <summary>Placeholder shell for step 1: shows who is signed in and lets the user sign out.</summary>
public partial class MainWindow : Window
{
    private static readonly TimeSpan LogoutTimeout = TimeSpan.FromSeconds(10);

    private readonly IAuthService _auth;
    private readonly ISessionContext _session;
    private readonly WindowNavigator _navigator;
    private readonly ILogger<MainWindow> _logger;
    private bool _signingOut;
    private bool _signedOut;

    public MainWindow(IAuthService auth, ISessionContext session, WindowNavigator navigator, ILogger<MainWindow> logger)
    {
        _auth = auth;
        _session = session;
        _navigator = navigator;
        _logger = logger;
        InitializeComponent();
    }

    /// <summary>Closing the window ends the session first, then closes for real (which exits the application).</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_signedOut)
        {
            e.Cancel = true;
            if (!_signingOut)
            {
                CloseAfterSignOut();
            }
        }

        base.OnClosing(e);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AuthenticatedUser? user = _session.CurrentUser;
        if (user is null)
        {
            // Should not happen: the window is only opened after a successful login.
            LogNoUser();
            _signedOut = true;
            _navigator.Show<LoginWindow>();
            return;
        }

        lblUser.Text = Texts.Format("Main_SignedInAs", user.Username, RoleName(user.Role));
    }

    private static string RoleName(Role role)
    {
        return role switch
        {
            Role.Admin => Texts.Get("Role_Admin"),
            Role.Operator => Texts.Get("Role_Operator"),
            _ => role.ToString(),
        };
    }

    private async void BtnSignOut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SignOutAsync();
            _navigator.Show<LoginWindow>();
        }
        catch (Exception ex)
        {
            LogSignOutFailed(ex);
            IsEnabled = true;
            Dialogs.ShowError("Error_Generic", this);
        }
    }

    private async void CloseAfterSignOut()
    {
        try
        {
            await SignOutAsync();
            Close();
        }
        catch (Exception ex)
        {
            LogCloseSignOutFailed(ex);
            _signedOut = true;
            Close();
        }
    }

    /// <summary>Ends the session. A database failure is logged and does not keep the user signed in locally.</summary>
    private async Task SignOutAsync()
    {
        if (_signingOut)
        {
            return;
        }

        _signingOut = true;
        IsEnabled = false;
        try
        {
            using var timeout = new CancellationTokenSource(LogoutTimeout);
            await _auth.LogoutAsync(timeout.Token);
        }
        catch (Exception ex)
        {
            LogLogoutFailed(ex);
        }
        finally
        {
            _signedOut = true;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Main window opened without a signed-in user")]
    private partial void LogNoUser();

    [LoggerMessage(Level = LogLevel.Error, Message = "Sign-out failed")]
    private partial void LogSignOutFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sign-out on close failed")]
    private partial void LogCloseSignOutFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Logout call failed")]
    private partial void LogLogoutFailed(Exception ex);
}
