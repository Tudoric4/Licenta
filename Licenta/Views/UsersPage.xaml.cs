using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

/// <summary>
/// The Users page. The code here only moves passwords from the password boxes to the
/// view-model and clears the boxes; everything else is bound.
/// </summary>
public partial class UsersPage : Page
{
    private readonly UsersViewModel _viewModel;

    public UsersPage(UsersViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // Locking hides the page without unloading it.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
            {
                ClearPasswords();
            }
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        await _viewModel.OnNavigatedToAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        // Leaving the page must not leave typed passwords behind.
        ClearPasswords();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(UsersViewModel.IsCreateFormOpen):
                ClearPasswords();
                if (_viewModel.IsCreateFormOpen)
                {
                    NewUsernameInput.Focus();
                }

                break;

            case nameof(UsersViewModel.ResetTarget):
                ClearPasswords();
                if (_viewModel.IsResetFormOpen)
                {
                    ResetPasswordInput.Focus();
                }

                break;
        }
    }

    private async void OnCreateUserClick(object sender, RoutedEventArgs e)
    {
        bool created;
        try
        {
            created = await _viewModel.CreateUserAsync(NewPasswordInput.Password, NewPasswordConfirmInput.Password);
        }
        finally
        {
            NewPasswordInput.Clear();
            NewPasswordConfirmInput.Clear();
        }

        if (!created && _viewModel.IsCreateFormOpen)
        {
            NewPasswordInput.Focus();
        }
    }

    private async void OnResetPasswordClick(object sender, RoutedEventArgs e)
    {
        bool done;
        try
        {
            done = await _viewModel.ResetPasswordAsync(ResetPasswordInput.Password, ResetPasswordConfirmInput.Password);
        }
        finally
        {
            ResetPasswordInput.Clear();
            ResetPasswordConfirmInput.Clear();
        }

        if (!done && _viewModel.IsResetFormOpen)
        {
            ResetPasswordInput.Focus();
        }
    }

    private void OnCancelFormClick(object sender, RoutedEventArgs e)
    {
        ClearPasswords();
        _viewModel.CloseFormsCommand.Execute(null);
    }

    private void ClearPasswords()
    {
        NewPasswordInput.Clear();
        NewPasswordConfirmInput.Clear();
        ResetPasswordInput.Clear();
        ResetPasswordConfirmInput.Clear();
    }
}
