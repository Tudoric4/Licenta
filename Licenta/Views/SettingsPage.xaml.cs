using System.Windows;
using System.Windows.Controls;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

public partial class SettingsPage : Page
{
    private readonly SettingsViewModel _viewModel;

    public SettingsPage(SettingsViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => ClearPasswords();

        // Locking hides the page without unloading it; typed passwords must not survive that.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
            {
                ClearPasswords();
            }
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _viewModel.OnNavigatedToAsync();

    private async void OnChangePasswordClick(object sender, RoutedEventArgs e)
    {
        bool changed;
        try
        {
            changed = await _viewModel.ChangePasswordAsync(
                CurrentPasswordInput.Password,
                NewPasswordInput.Password,
                ConfirmPasswordInput.Password);
        }
        finally
        {
            ClearPasswords();
        }

        if (!changed && IsLoaded)
        {
            CurrentPasswordInput.Focus();
        }
    }

    private void ClearPasswords()
    {
        CurrentPasswordInput.Clear();
        NewPasswordInput.Clear();
        ConfirmPasswordInput.Clear();
    }
}
