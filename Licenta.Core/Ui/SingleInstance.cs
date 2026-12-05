namespace Licenta.Core.Ui;

/// <summary>
/// Keeps one copy of the application per computer: every copy would start its own ML server on
/// the same graphics card, and the two would not know about each other. The first copy creates a
/// named system object and holds it until it is disposed; a later copy finds the name taken.
/// The object disappears with the process, so a copy that crashed blocks nobody.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    /// <summary>Machine-wide (all Windows accounts of the computer share the graphics card).</summary>
    public const string DefaultName = @"Global\Licenta.VisualInspection.7c2f4b1e-5d0a-4e93-9a61-3f8b6c0d2e57";

    private Mutex? _mutex;

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    /// <summary>Null when a process on this computer already holds <paramref name="name"/>.</summary>
    public static SingleInstance? TryAcquire(string name = DefaultName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        try
        {
            // Never owned or waited for: whoever created the object is the one copy.
            var mutex = new Mutex(initiallyOwned: false, name, out var createdNew);
            if (createdNew)
            {
                return new SingleInstance(mutex);
            }

            mutex.Dispose();
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // The object exists and belongs to another Windows account: a copy runs there.
            return null;
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _mutex, null)?.Dispose();
}
