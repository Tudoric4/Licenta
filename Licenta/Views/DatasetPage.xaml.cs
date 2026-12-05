using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

/// <summary>The colour swatch next to a defect type: its class index turned into the colour the mask uses.</summary>
[ValueConversion(typeof(byte), typeof(Brush))]
public sealed class ClassIndexToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var index = value switch
        {
            byte b => b,
            int i when i is > 0 and <= byte.MaxValue => (byte)i,
            _ => (byte)1,
        };
        var brush = new SolidColorBrush(DefectPalette.ColorFor(index));
        brush.Freeze();
        return brush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// The Dataset page. The code here shows the camera preview (pictures arrive on a background
/// thread) and closes the camera when the page is left; everything else is bound.
/// </summary>
public partial class DatasetPage : Page
{
    private readonly DatasetViewModel _viewModel;
    private WriteableBitmap? _preview;
    private byte[]? _previewBuffer;
    private int _previewPending;

    public DatasetPage(DatasetViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // Locking hides the page without unloading it: the camera must not stay on behind the lock screen.
        IsVisibleChanged += OnIsVisibleChanged;
    }

    // Raised every time the page is shown; expected failures are handled by the view-model.
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.CameraFrameAvailable += OnCameraFrameAvailable;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        await _viewModel.OnNavigatedToAsync();
    }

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
        if (e.PropertyName == nameof(DatasetViewModel.IsCameraOpen) && !_viewModel.IsCameraOpen)
        {
            ClearPreview();
        }
    }

    private void OnFitViewClick(object sender, RoutedEventArgs e) => Canvas.ResetView();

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
        if (!_viewModel.IsCameraOpen || _viewModel.GetCameraPreviewFrame(_previewBuffer) is not { } frame)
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
