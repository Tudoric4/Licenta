using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Licenta.Core.Ui;
using Licenta.Views;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Abstractions;

namespace Licenta.Services;

/// <summary>
/// Owns the single top-level window. Each window gets its own service scope (its view-models,
/// pages and dialogs), disposed when the window is replaced, so nothing of one sign-in survives
/// into the next. The next window opens before the previous one closes (once the next one has
/// drawn itself), so the application never has a moment without a window. Because the application uses
/// <see cref="ShutdownMode.OnExplicitShutdown"/>, closing the current window by any other means
/// (for example the title bar button) shuts the application down from here.
/// </summary>
public sealed class WindowNavigator : IAppNavigator
{
    private readonly IServiceScopeFactory _scopes;
    private Window? _current;
    private IServiceScope? _currentScope;

    public WindowNavigator(IServiceScopeFactory scopes)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
    }

    public void ShowLogin(LoginNotice notice = LoginNotice.None) =>
        Show<LoginWindow>(window => window.ViewModel.ShowNotice(notice));

    public void ShowShell() => Show<ShellWindow>(null);

    public void ShowFirstAdmin() => Show<FirstAdminWindow>(null);

    /// <summary>Creates <typeparamref name="TWindow"/> in a new scope, shows it and closes the previous window. UI thread only.</summary>
    private void Show<TWindow>(Action<TWindow>? configure)
        where TWindow : Window
    {
        IServiceScope scope = _scopes.CreateScope();
        TWindow next;
        try
        {
            next = scope.ServiceProvider.GetRequiredService<TWindow>();
            configure?.Invoke(next);
        }
        catch
        {
            scope.Dispose();
            throw;
        }

        Window? previous = _current;
        IServiceScope? previousScope = _currentScope;
        _current = next;
        _currentScope = scope;

        next.Closed += OnWindowClosed;
        next.Show();
        next.Activate();

        if (previous is null)
        {
            previousScope?.Dispose();
            return;
        }

        // From now on, closing the previous window is not the user leaving the application.
        previous.Closed -= OnWindowClosed;

        // The previous window closes only once the new one has drawn itself. Closing it in the
        // same pass, while the new window presents its first frame, sometimes lost that frame:
        // the new window stayed blank except for the few spots redrawn later (for example a
        // login window showing only its two boxes). Background priority runs after rendering.
        next.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => CloseReplaced(next, previous, previousScope));
    }

    /// <summary>Closes the window that <paramref name="next"/> replaced, then has <paramref name="next"/> drawn in full once more.</summary>
    private static void CloseReplaced(Window next, Window previous, IServiceScope? previousScope)
    {
        try
        {
            if (previous is ShellWindow shell)
            {
                shell.CloseForNavigation();
            }
            else
            {
                previous.Close();
            }
        }
        finally
        {
            // Cancels whatever the previous window's view-models still have in flight.
            previousScope?.Dispose();
        }

        // Whatever the timing, the new window repaints all of itself (as on a WM_PAINT from Windows).
        var handle = new WindowInteropHelper(next).Handle;
        if (handle != IntPtr.Zero)
        {
            _ = InvalidateRect(handle, IntPtr.Zero, false);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _current))
        {
            return;
        }

        _current = null;
        _currentScope?.Dispose();
        _currentScope = null;
        Application.Current.Shutdown();
    }
}

/// <summary>Creates the pages of the main window from that window's service scope.</summary>
public sealed class ScopedPageProvider : INavigationViewPageProvider
{
    private readonly IServiceProvider _services;

    public ScopedPageProvider(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    public object? GetPage(Type pageType) => _services.GetService(pageType);
}
