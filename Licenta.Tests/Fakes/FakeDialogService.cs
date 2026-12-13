using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

internal sealed class FakeDialogService : IDialogService
{
    public bool Answer { get; set; } = true;

    public List<(string Title, string Message, string ConfirmText, string CancelText)> Calls { get; } = [];

    /// <summary>When set, the question stays open until the test answers it (or the token is cancelled).</summary>
    public TaskCompletionSource<bool>? Open { get; set; }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, CancellationToken cancellationToken = default)
    {
        Calls.Add((title, message, confirmText, cancelText));
        return Open is { } open ? open.Task.WaitAsync(cancellationToken) : Task.FromResult(Answer);
    }
}
