using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

internal sealed class FakeSessionGuard : ISessionGuard
{
    public int Calls { get; private set; }

    /// <summary>Handles of <see cref="KeepSessionAlive"/> not disposed yet.</summary>
    public int KeptAlive { get; private set; }

    /// <summary>How many times <see cref="KeepSessionAlive"/> was called.</summary>
    public int KeepAliveRequests { get; private set; }

    public Task VerifySessionAsync(CancellationToken cancellationToken = default)
    {
        Calls++;
        return Task.CompletedTask;
    }

    public Task<bool> RenewSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    public IDisposable KeepSessionAlive()
    {
        KeepAliveRequests++;
        KeptAlive++;
        return new Handle(this);
    }

    private sealed class Handle(FakeSessionGuard owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner.KeptAlive--;
            }
        }
    }
}
