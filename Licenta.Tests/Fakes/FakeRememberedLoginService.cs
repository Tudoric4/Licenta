using Licenta.Core.Auth;

namespace Licenta.Tests.Fakes;

/// <summary>An <see cref="IRememberedLoginService"/> that records its calls and resumes a scripted user.</summary>
public sealed class FakeRememberedLoginService : IRememberedLoginService
{
    public int Remembers { get; private set; }

    public int Resumes { get; private set; }

    public int Forgets { get; private set; }

    /// <summary>What <see cref="ResumeAsync"/> answers.</summary>
    public AuthenticatedUser? ResumeResult { get; set; }

    /// <summary>Runs on each resume (for example to sign the user in, as the real service does).</summary>
    public Action? OnResume { get; set; }

    public Exception? ResumeException { get; set; }

    /// <summary>When set, resumes wait for it.</summary>
    public TaskCompletionSource? ResumeGate { get; set; }

    public Task RememberAsync(CancellationToken cancellationToken = default)
    {
        Remembers++;
        return Task.CompletedTask;
    }

    public async Task<AuthenticatedUser?> ResumeAsync(CancellationToken cancellationToken = default)
    {
        Resumes++;
        if (ResumeGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (ResumeException is not null)
        {
            throw ResumeException;
        }

        OnResume?.Invoke();
        return ResumeResult;
    }

    public Task ForgetAsync(CancellationToken cancellationToken = default)
    {
        Forgets++;
        return Task.CompletedTask;
    }
}
