using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

/// <summary>Counts the requests to keep the computer awake and the ones still held.</summary>
internal sealed class FakeSystemAwake : ISystemAwake
{
    private int _held;
    private int _requests;

    /// <summary>Handles of <see cref="KeepAwake"/> not disposed yet.</summary>
    public int Held => Volatile.Read(ref _held);

    /// <summary>How many times <see cref="KeepAwake"/> was called.</summary>
    public int Requests => Volatile.Read(ref _requests);

    public IDisposable KeepAwake()
    {
        Interlocked.Increment(ref _requests);
        Interlocked.Increment(ref _held);
        return new Handle(this);
    }

    private sealed class Handle(FakeSystemAwake owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._held);
            }
        }
    }
}
