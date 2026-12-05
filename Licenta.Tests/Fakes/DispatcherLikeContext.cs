using System.Collections.Concurrent;

namespace Licenta.Tests.Fakes;

/// <summary>
/// A single-threaded synchronization context that behaves like the WPF dispatcher in the one way
/// that matters to code written around <c>await</c>: every callback runs under a context
/// instance of its own, so a continuation is never run inline by the code that completes a
/// task; it is always queued and runs later, in the order it was queued. Without a context (the
/// usual state of a test) continuations run inline, which hides every "something else ran in
/// between" defect.
/// </summary>
internal sealed class DispatcherLikeContext : SynchronizationContext
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue;

    private DispatcherLikeContext(ConcurrentQueue<(SendOrPostCallback Callback, object? State)> queue) => _queue = queue;

    /// <summary>Queued; what is posted after the body completed (a timer winding down) is never run.</summary>
    public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    public override SynchronizationContext CreateCopy() => new DispatcherLikeContext(_queue);

    /// <summary>Runs <paramref name="body"/> and everything it awaits on the calling thread, until it completes.</summary>
    public static void Run(Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var previous = Current;
        var queue = new ConcurrentQueue<(SendOrPostCallback Callback, object? State)>();
        try
        {
            SetSynchronizationContext(new DispatcherLikeContext(queue));
            var task = body();
            var started = Environment.TickCount64;
            while (!task.IsCompleted)
            {
                if (Environment.TickCount64 - started > Limit.TotalMilliseconds)
                {
                    throw new TimeoutException("The test body did not complete.");
                }

                if (queue.TryDequeue(out var work))
                {
                    // A new instance for every callback, as the dispatcher does.
                    SetSynchronizationContext(new DispatcherLikeContext(queue));
                    work.Callback(work.State);
                }
                else
                {
                    // Something off this thread (a timer, the thread pool) has to complete first.
                    Thread.Sleep(1);
                }
            }

            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }
}
