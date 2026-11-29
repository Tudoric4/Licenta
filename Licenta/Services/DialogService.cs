using System.Diagnostics.CodeAnalysis;
using System.Windows;
using Licenta.Core.Ui;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Licenta.Services;

/// <summary>
/// Confirmation dialogs shown inside the main window. One instance per main window; the window
/// gives it the host element and dismisses open dialogs when it locks.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "Disposed through IDisposable by the window's service scope.")]
public sealed class DialogService : IDialogService, IDisposable
{
    private const double MessageMaxWidth = 420;

    private readonly Lock _gate = new();
    private ContentDialogHost? _host;
    private CancellationTokenSource _open = new();
    private bool _disposed;

    public void SetHost(ContentDialogHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>Closes every open dialog as if it had been cancelled.</summary>
    public void DismissAll()
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            previous = _open;
            _open = new CancellationTokenSource();
        }

        previous.Cancel();
        previous.Dispose();
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, CancellationToken cancellationToken = default)
    {
        if (_host is not { } host)
        {
            throw new InvalidOperationException("The dialog host was not set.");
        }

        CancellationToken dismissed;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            dismissed = _open.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, dismissed);
        var dialog = new ContentDialog(host)
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = MessageMaxWidth },
            PrimaryButtonText = confirmText,
            CloseButtonText = cancelText,

            // The safe answer is the default: Enter does not confirm.
            DefaultButton = ContentDialogButton.Close,
        };

        try
        {
            return await dialog.ShowAsync(linked.Token) == ContentDialogResult.Primary;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Dismissed because the window locked: same as Cancel.
            return false;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource open;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            open = _open;
        }

        open.Cancel();
        open.Dispose();
    }
}
