using System.Windows;
using Licenta.Core.ViewModels;
using Wpf.Ui.Controls;

namespace Licenta.Views;

/// <summary>
/// Sign-in screen. The only code here is what a view-model cannot do without WPF types: it
/// hands the password to the view-model, clears the password box and moves the focus.
/// </summary>
public partial class LoginWindow : FluentWindow
{
    public LoginWindow(LoginViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) => UsernameInput.Focus();
    }

    public LoginViewModel ViewModel { get; }

    private async void OnSignInClick(object sender, RoutedEventArgs e)
    {
        bool signedIn;
        try
        {
            signedIn = await ViewModel.SignInAsync(PasswordInput.Password);
        }
        finally
        {
            // The password never stays in the box, whatever the outcome.
            PasswordInput.Clear();
        }

        if (!signedIn && IsLoaded)
        {
            (ViewModel.FocusField == FormField.Username ? (UIElement)UsernameInput : PasswordInput).Focus();
        }
    }
}
