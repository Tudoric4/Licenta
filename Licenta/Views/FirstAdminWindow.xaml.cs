using System.Windows;
using Licenta.Core.ViewModels;
using Wpf.Ui.Controls;

namespace Licenta.Views;

/// <summary>Shown on the first run, when the database has no accounts yet.</summary>
public partial class FirstAdminWindow : FluentWindow
{
    private readonly FirstAdminViewModel _viewModel;

    public FirstAdminWindow(FirstAdminViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += (_, _) => UsernameInput.Focus();
    }

    private async void OnCreateClick(object sender, RoutedEventArgs e)
    {
        bool left;
        try
        {
            left = await _viewModel.CreateAsync(PasswordInput.Password, ConfirmInput.Password);
        }
        finally
        {
            PasswordInput.Clear();
            ConfirmInput.Clear();
        }

        if (!left && IsLoaded)
        {
            (_viewModel.FocusField == FormField.Username ? (UIElement)UsernameInput : PasswordInput).Focus();
        }
    }
}
