using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

internal sealed class FakeSessionGuard : ISessionGuard
{
    public int Calls { get; private set; }

    public bool IsLocked { get; set; }

    /// <summary>Handles of <see cref="KeepSessionAlive"/> not disposed yet.</summary>
    public int KeptAlive { get; private set; }

    /// <summary>How many times <see cref="KeepSessionAlive"/> was called.</summary>
    public int KeepAliveRequests { get; private set; }

    /// <summary>What <see cref="RenewSessionAsync"/> answers.</summary>
    public bool RenewResult { get; set; }

    /// <summary>When set, <see cref="RenewSessionAsync"/> answers only once the test completes it (or the token is cancelled).</summary>
    public TaskCompletionSource? RenewGate { get; set; }

    /// <summary>Thrown by <see cref="RenewSessionAsync"/>: what a guard that breaks its promise would do.</summary>
    public Exception? RenewException { get; set; }

    public int RenewCalls { get; private set; }

    /// <summary>The thread each <see cref="RenewSessionAsync"/> call arrived on.</summary>
    public List<int> RenewThreads { get; } = [];

    public List<CancellationToken> RenewTokens { get; } = [];

    /// <summary>Handles kept alive at the moment of each <see cref="RenewSessionAsync"/> call.</summary>
    public List<int> KeptAliveAtRenew { get; } = [];

    /// <summary>Handles kept alive at the moment of each <see cref="VerifySessionAsync"/> call.</summary>
    public List<int> KeptAliveAtVerify { get; } = [];

    /// <summary>Runs inside each <see cref="VerifySessionAsync"/> call.</summary>
    public Action? OnVerify { get; set; }

    public Task VerifySessionAsync(CancellationToken cancellationToken = default)
    {
        Calls++;
        KeptAliveAtVerify.Add(KeptAlive);
        OnVerify?.Invoke();
        return Task.CompletedTask;
    }

    public async Task<bool> RenewSessionAsync(CancellationToken cancellationToken = default)
    {
        RenewCalls++;
        RenewThreads.Add(Environment.CurrentManagedThreadId);
        RenewTokens.Add(cancellationToken);
        KeptAliveAtRenew.Add(KeptAlive);
        if (RenewException is { } exception)
        {
            throw exception;
        }

        if (RenewGate is { } gate)
        {
            try
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The real guard never throws: a cancelled wait is "no new session".
                return false;
            }
        }

        return RenewResult;
    }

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
