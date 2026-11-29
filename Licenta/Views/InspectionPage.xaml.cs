using System.Windows;
using System.Windows.Controls;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

public partial class InspectionPage : Page
{
    private readonly InspectionViewModel _viewModel;

    public InspectionPage(InspectionViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    // Raised every time the page is shown; expected failures are handled by the view-model.
    private async void OnLoaded(object sender, RoutedEventArgs e) => await _viewModel.OnNavigatedToAsync();
}
