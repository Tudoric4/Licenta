using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

internal sealed class FakeSessionGuard : ISessionGuard
{
    public int Calls { get; private set; }

    public Task VerifySessionAsync(CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.CompletedTask;
    }
}
