using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

/// <summary>
/// The Inspection page. The code here tells the view-model when the page is shown and hidden
/// (the camera must not stay on behind another page or the lock screen) and draws the live
/// picture of a camera started without a trained model (frames arrive on a background thread).
/// </summary>
public partial class InspectionPage : Page
{
    private readonly InspectionViewModel _viewModel;
    private WriteableBitmap? _preview;
    private byte[]? _previewBuffer;
    private int _previewPending;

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
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.CameraFrameAvailable += OnCameraFrameAvailable;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        await _viewModel.OnNavigatedToAsync();
    }

    private void OnFeedbackFitViewClick(object sender, RoutedEventArgs e) => FeedbackCanvas.ResetView();

    private async void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.CameraFrameAvailable -= OnCameraFrameAvailable;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        await _viewModel.OnNavigatedFromAsync();
        ClearPreview();
    }

    private async void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false)
        {
            await _viewModel.OnNavigatedFromAsync();
            ClearPreview();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InspectionViewModel.IsPreviewOnly) && !_viewModel.IsPreviewOnly)
        {
            ClearPreview();
        }
    }

    /// <summary>Background thread. At most one refresh is queued, so a fast camera cannot flood the UI thread.</summary>
    private void OnCameraFrameAvailable(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _previewPending, 1) == 0)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, ShowCameraFrame);
        }
    }

    private void ShowCameraFrame()
    {
        Interlocked.Exchange(ref _previewPending, 0);
        if (!_viewModel.IsPreviewOnly || _viewModel.GetCameraPreviewFrame(_previewBuffer) is not { } frame)
        {
            return;
        }

        _previewBuffer = frame.Bgra;
        if (_preview is null || _preview.PixelWidth != frame.Width || _preview.PixelHeight != frame.Height)
        {
            _preview = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgr32, null);
            CameraPreview.Source = _preview;
        }

        _preview.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Bgra, frame.Width * 4, 0);
    }

    private void ClearPreview()
    {
        CameraPreview.Source = null;
        _preview = null;
        _previewBuffer = null;
    }
}
