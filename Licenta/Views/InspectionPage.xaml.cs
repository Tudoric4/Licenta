using System.Windows;
using System.Windows.Controls;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

/// <summary>
/// The Inspection page. The code here only tells the view-model when the page is shown and
/// hidden: the camera must not stay on behind another page or the lock screen.
/// </summary>
public partial class InspectionPage : Page
{
    private readonly InspectionViewModel _viewModel;

    public InspectionPage(InspectionViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // Locking hides the page without unloading it.
        IsVisibleChanged += OnIsVisibleChanged;
    }

    // Raised every time the page is shown; expected failures are handled by the view-model.
    private async void OnLoaded(object sender, RoutedEventArgs e) => await _viewModel.OnNavigatedToAsync();

    private void OnFeedbackFitViewClick(object sender, RoutedEventArgs e) => FeedbackCanvas.ResetView();

    private async void OnUnloaded(object sender, RoutedEventArgs e) => await _viewModel.OnNavigatedFromAsync();

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false)
        {
            await _viewModel.OnNavigatedFromAsync();
        }
    }
}
