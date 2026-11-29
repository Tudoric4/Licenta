using System.Windows;
using Licenta.Core.Ui;
using Licenta.Views;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui.Abstractions;

namespace Licenta.Services;

/// <summary>
/// Owns the single top-level window. Each window gets its own service scope (its view-models,
/// pages and dialogs), disposed when the window is replaced, so nothing of one sign-in survives
/// into the next. The next window opens before the previous one closes, so the application
/// never has a moment without a window. Because the application uses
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

        if (previous is not null)
        {
            previous.Closed -= OnWindowClosed;
            if (previous is ShellWindow shell)
            {
                shell.CloseForNavigation();
            }
            else
            {
                previous.Close();
            }
        }

        // Cancels whatever the previous window's view-models still have in flight.
        previousScope?.Dispose();
    }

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
