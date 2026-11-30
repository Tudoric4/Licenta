using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

/// <summary>The Projects page. Everything is bound; the code only moves the focus into a form that opens.</summary>
public partial class ProjectsPage : Page
{
    private readonly ProjectsViewModel _viewModel;

    public ProjectsPage(ProjectsViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // Raised every time the page is shown; expected failures are handled by the view-model.
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        await _viewModel.OnNavigatedToAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectsViewModel.IsFormOpen) && _viewModel.IsFormOpen)
        {
            ProjectNameInput.Focus();
        }
    }
}
