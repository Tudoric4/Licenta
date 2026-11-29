using System.Windows;
using Microsoft.Extensions.DependencyInjection;

namespace Licenta;

/// <summary>
/// Owns the single top-level window. Opens the next window before closing the previous one,
/// so the application never has a moment without a window. Because the application uses
/// <see cref="ShutdownMode.OnExplicitShutdown"/>, closing the current window by any other
/// means (for example the title bar button) shuts the application down from here.
/// </summary>
public sealed class WindowNavigator
{
    private readonly IServiceProvider _services;
    private Window? _current;

    public WindowNavigator(IServiceProvider services)
    {
        _services = services;
    }

    /// <summary>Creates <typeparamref name="TWindow"/> from the container, shows it and closes the previous window. UI thread only.</summary>
    public void Show<TWindow>()
        where TWindow : Window
    {
        TWindow next = _services.GetRequiredService<TWindow>();
        Window? previous = _current;
        _current = next;
        next.Closed += OnWindowClosed;
        next.Show();
        next.Activate();

        if (previous is not null)
        {
            previous.Closed -= OnWindowClosed;
            previous.Close();
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _current))
        {
            _current = null;
            Application.Current.Shutdown();
        }
    }
}
