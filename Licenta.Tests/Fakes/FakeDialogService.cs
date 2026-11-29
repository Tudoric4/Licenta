using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

internal sealed class FakeDialogService : IDialogService
{
    public bool Answer { get; set; } = true;

    public List<(string Title, string Message, string ConfirmText, string CancelText)> Calls { get; } = [];

    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, CancellationToken cancellationToken = default)
    {
        Calls.Add((title, message, confirmText, cancelText));
        return Task.FromResult(Answer);
    }
}
