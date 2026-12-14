using System.Windows;
using System.Windows.Controls;
using Licenta.Core.ViewModels;

namespace Licenta.Views;

/// <summary>
/// The Cameras page. The code here only moves the camera password from its box to the
/// view-model and clears the box; everything else is bound.
/// </summary>
public partial class CamerasPage : Page
{
    private readonly CamerasViewModel _viewModel;

    public CamerasPage(CamerasViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        InitializeComponent();
        Loaded += OnLoaded;
        viewModel.EditorReset += (_, _) => CameraPasswordInput.Clear();
        Unloaded += (_, _) => CameraPasswordInput.Clear();

        // Locking hides the page without unloading it; a typed password must not survive that.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is false)
            {
                CameraPasswordInput.Clear();
            }
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _viewModel.OnNavigatedToAsync();

    private async void OnSaveCameraClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.SaveCameraAsync(CameraPasswordInput.Password);
        }
        finally
        {
            // Never kept in the box: a saved password is shown only as "a password is saved".
            CameraPasswordInput.Clear();
        }
    }
}
