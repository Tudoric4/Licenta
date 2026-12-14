using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Licenta.Core.Retraining;
using Licenta.Core.Ui;
using Licenta.Core.ViewModels;
using Licenta.Resources;
using Licenta.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wpf.Ui.Controls;

namespace Licenta.Views;

/// <summary>
/// The main window: title bar with the signed-in user, side menu, page area, lock screen.
/// What the user may open is decided by <see cref="ShellViewModel"/> (through
/// <see cref="NavigationPolicy"/>); this class only builds the menu from that list and refuses
/// any navigation the view-model refuses.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The token source is disposed in OnClosed.")]
public partial class ShellWindow : FluentWindow
{
    /// <summary>The page shown for each entry of the menu, and its icon.</summary>
    private static readonly Dictionary<AppPage, (Type PageType, SymbolRegular Icon)> PageMap = new()
    {
        [AppPage.Dashboard] = (typeof(DashboardPage), SymbolRegular.Home24),
        [AppPage.Projects] = (typeof(ProjectsPage), SymbolRegular.Folder24),
        [AppPage.Dataset] = (typeof(DatasetPage), SymbolRegular.ImageMultiple24),
        [AppPage.Training] = (typeof(TrainingPage), SymbolRegular.BrainCircuit24),
        [AppPage.Inspection] = (typeof(InspectionPage), SymbolRegular.ScanCamera24),
        [AppPage.History] = (typeof(HistoryPage), SymbolRegular.History24),
        [AppPage.Cameras] = (typeof(CamerasPage), SymbolRegular.Video24),
        [AppPage.Users] = (typeof(UsersPage), SymbolRegular.People24),
        [AppPage.Settings] = (typeof(SettingsPage), SymbolRegular.Settings24),
    };

    private readonly ShellViewModel _viewModel;
    private readonly DialogService _dialogs;
    private readonly ILogger<ShellWindow> _logger;
    private readonly CancellationTokenSource _closing = new();
    private readonly IServiceProvider _services;
    private Point _lastMousePosition;
    private bool _inputHooked;
    private bool _closeAllowed;
    private bool _closeRequested;

    public ShellWindow(ShellViewModel viewModel, DialogService dialogs, IServiceProvider services, ILogger<ShellWindow> logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _services = services;

        DataContext = viewModel;
        InitializeComponent();

        _dialogs.SetHost(DialogHost);
        Navigation.SetPageProviderService(new ScopedPageProvider(services));
        BuildMenu();

        Navigation.Navigating += OnNavigating;
        Navigation.Navigated += OnNavigated;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.PageRequested += OnPageRequested;
        Loaded += OnLoaded;
    }

    /// <summary>Closes the window because another one replaces it; the session is not touched.</summary>
    internal void CloseForNavigation()
    {
        _closeAllowed = true;
        Close();
    }

    /// <summary>Closing the window ends the session first, then closes for real (which exits the application).</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closeAllowed)
        {
            e.Cancel = true;
            if (!_closeRequested)
            {
                _closeRequested = true;
                CloseAfterSignOut();
            }
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing.Cancel();
        _closing.Dispose();

        if (_inputHooked)
        {
            InputManager.Current.PreProcessInput -= OnPreProcessInput;
            _inputHooked = false;
        }

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.PageRequested -= OnPageRequested;
        Navigation.Navigating -= OnNavigating;
        Navigation.Navigated -= OnNavigated;
        base.OnClosed(e);
    }

    private static AppPage? PageOf(object? page)
    {
        if (page is null)
        {
            return null;
        }

        Type type = page.GetType();
        foreach (KeyValuePair<AppPage, (Type PageType, SymbolRegular Icon)> entry in PageMap)
        {
            if (entry.Value.PageType == type)
            {
                return entry.Key;
            }
        }

        return null;
    }

    /// <summary>One menu entry per page the view-model allows; Users and Settings go to the bottom.</summary>
    private void BuildMenu()
    {
        foreach (AppPage page in _viewModel.Pages)
        {
            (Type pageType, SymbolRegular icon) = PageMap[page];
            var item = new NavigationViewItem
            {
                Name = "Nav" + page,
                Icon = new SymbolIcon { Symbol = icon },
                TargetPageType = pageType,
                NavigationCacheMode = NavigationCacheMode.Required,
            };
            item.SetBinding(ContentProperty, LocExtension.CreateBinding(TextKeys.ForPage(page)));

            (page is AppPage.Users or AppPage.Settings ? Navigation.FooterMenuItems : Navigation.MenuItems).Add(item);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;

        InputManager.Current.PreProcessInput += OnPreProcessInput;
        _inputHooked = true;

        Navigation.Navigate(PageMap[_viewModel.CurrentPage].PageType);

        // A due re-training starts by itself even if the Training page was never opened. Resolved
        // here, on the UI thread, from the scope of this window: the same view-model as the page.
        if (_viewModel.Pages.Contains(AppPage.Training))
        {
            _viewModel.UseRetrainingTrigger(_services.GetRequiredService<IRetrainingTrigger>());
        }

        RunWatch();
    }

    private async void RunWatch()
    {
        try
        {
            await _viewModel.RunWatchAsync(_closing.Token);
        }
        catch (OperationCanceledException)
        {
            // The window closed.
        }
        catch (Exception ex)
        {
            LogWatchFailed(ex);
        }
    }

    private void OnNavigating(NavigationView sender, NavigatingCancelEventArgs args)
    {
        // The menu only contains allowed pages; this also stops any other way of reaching a page.
        if (PageOf(args.Page) is not { } page || !_viewModel.CanNavigateTo(page))
        {
            args.Cancel = true;
        }
    }

    private void OnNavigated(NavigationView sender, NavigatedEventArgs args)
    {
        if (PageOf(args.Page) is { } page)
        {
            _viewModel.NavigateTo(page);
        }
    }

    /// <summary>A page asked for another one (the start page opening a project); the menu follows.</summary>
    private void OnPageRequested(object? sender, AppPage page) => Navigation.Navigate(PageMap[page].PageType);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.IsLocked))
        {
            return;
        }

        UnlockPasswordInput.Clear();
        if (_viewModel.IsLocked)
        {
            // A confirmation left open must not be answered by whoever unlocks later.
            _dialogs.DismissAll();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => UnlockPasswordInput.Focus());
        }
    }

    private async void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        bool unlocked;
        try
        {
            unlocked = await _viewModel.UnlockAsync(UnlockPasswordInput.Password);
        }
        finally
        {
            UnlockPasswordInput.Clear();
        }

        if (!unlocked && IsLoaded && _viewModel.IsLocked)
        {
            UnlockPasswordInput.Focus();
        }
    }

    /// <summary>
    /// Reports real keyboard and mouse input to the view-model. WPF also raises mouse-move events
    /// by itself after layout changes, so a move counts only when the pointer changed position.
    /// </summary>
    private void OnPreProcessInput(object sender, PreProcessInputEventArgs e)
    {
        switch (e.StagingItem.Input)
        {
            case KeyEventArgs or TextCompositionEventArgs or MouseButtonEventArgs or MouseWheelEventArgs or TouchEventArgs or StylusDownEventArgs:
                _viewModel.RecordActivity();
                break;

            case MouseEventArgs mouse when mouse.RoutedEvent == Mouse.PreviewMouseMoveEvent:
                Point position = mouse.GetPosition(this);
                if (position != _lastMousePosition)
                {
                    _lastMousePosition = position;
                    _viewModel.RecordActivity();
                }

                break;
        }
    }

    private async void CloseAfterSignOut()
    {
        try
        {
            IsEnabled = false;
            await _viewModel.EndSessionAsync();
        }
        catch (Exception ex)
        {
            LogCloseSignOutFailed(ex);
        }
        finally
        {
            _closeAllowed = true;
            Close();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The session watch stopped unexpectedly")]
    private partial void LogWatchFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Sign-out on close failed")]
    private partial void LogCloseSignOutFailed(Exception ex);
}
