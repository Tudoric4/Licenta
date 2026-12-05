namespace Licenta.Core.Inspection;

/// <summary>
/// Whether an inspection holds the graphics card in this application. The inspection service marks
/// it from the moment a session starts to open until it is closed; a training asks before it
/// writes anything, because the ML server would refuse its job only after the run was recorded.
/// One per application.
/// </summary>
public sealed class InspectionActivity
{
    private int _open;

    public bool IsInspecting => Volatile.Read(ref _open) > 0;

    /// <summary>Marks one inspection session; disposing the result (once is enough) ends the mark.</summary>
    internal IDisposable Enter()
    {
        Interlocked.Increment(ref _open);
        return new Mark(this);
    }

    private sealed class Mark(InspectionActivity owner) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0)
            {
                Interlocked.Decrement(ref owner._open);
            }
        }
    }
}
