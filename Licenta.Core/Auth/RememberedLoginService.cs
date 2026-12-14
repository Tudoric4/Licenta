using System.Security.Cryptography;
using Licenta.Core.Data;
using Licenta.Core.Logging;
using Licenta.Core.Security;
using Licenta.Core.Storage;
using Microsoft.Extensions.Logging;

namespace Licenta.Core.Auth;

/// <summary>
/// The login kept on this computer (docs/auth.md, "Login păstrat pe calculator"): once somebody
/// signs in, the application opens that account by itself at the next start, until sign-out.
/// </summary>
public interface IRememberedLoginService
{
    /// <summary>
    /// Keeps the account of the current session signed in on this computer, replacing whatever
    /// was kept before. Best effort: a failure is logged, the session is not touched.
    /// </summary>
    Task RememberAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a new session from the login kept on this computer and makes its user current.
    /// Null when nothing is kept, or what is kept is no longer valid (it is then removed).
    /// Throws <see cref="DataAccessException"/> when the database cannot be reached: the kept
    /// login stays, for the next try.
    /// </summary>
    Task<AuthenticatedUser?> ResumeAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes the login kept on this computer, here and on the server. Best effort, never throws for expected failures.</summary>
    Task ForgetAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps the token of a remembered login in <c>station/remembered-login.bin</c> below the data
/// root, encrypted for the Windows account (DPAPI through <see cref="ISecretProtector"/>); the
/// database keeps only its SHA-256. One kept login per computer and Windows account: the last
/// one who signed in.
/// </summary>
internal sealed class RememberedLoginService : IRememberedLoginService, IDisposable
{
    internal const string RelativePath = "station/remembered-login.bin";

    /// <summary>Far above the protected form of 32 bytes; a larger file is not ours.</summary>
    internal const int MaxFileBytes = 4 * 1024;

    private readonly IRememberedLoginRepository _repository;
    private readonly IAuthRepository _auth;
    private readonly IProjectStore _files;
    private readonly ISecretProtector _protector;
    private readonly SessionContext _session;
    private readonly ILogger<RememberedLoginService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Raised by every <see cref="ForgetAsync"/>: work begun before it keeps nothing.</summary>
    private int _generation;

    public RememberedLoginService(
        IRememberedLoginRepository repository,
        IAuthRepository auth,
        IProjectStore files,
        ISecretProtector protector,
        SessionContext session,
        ILogger<RememberedLoginService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _files = files ?? throw new ArgumentNullException(nameof(files));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task RememberAsync(CancellationToken cancellationToken = default)
    {
        // A sign-out that starts after this point wins: what this call makes is not kept.
        var generation = Volatile.Read(ref _generation);
        if (_session.CopySession() is not { } current)
        {
            return;
        }

        byte[]? token = null;
        byte[]? previous = null;
        var held = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            held = true;

            // Off the caller's (UI) thread: the file and DPAPI work below.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

            // Whatever was kept before (perhaps of another account) is replaced: it ends on the
            // server too, and the file goes even when no new login can be kept, so the computer
            // never falls back to an older account.
            previous = await ReadTokenAsync(cancellationToken).ConfigureAwait(false);
            if (previous is not null)
            {
                DeleteFile();
                await _repository.ForgetRememberedLoginAsync(previous, cancellationToken).ConfigureAwait(false);
            }

            token = await _repository.CreateRememberedLoginAsync(current.Token, cancellationToken).ConfigureAwait(false);
            if (token is null)
            {
                return;
            }

            if (!IsStillCurrent(generation, current.Token))
            {
                // Signed out (or another session took over) while the login was being made.
                await _repository.ForgetRememberedLoginAsync(token, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await WriteTokenAsync(token).ConfigureAwait(false);
            if (generation != Volatile.Read(ref _generation))
            {
                // A sign-out ran while the file was being written, without the gate.
                TryDeleteFile();
                await _repository.ForgetRememberedLoginAsync(token, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            _logger.LoginRemembered(current.User.UserId);
        }
        catch (Exception ex) when (ex is DataAccessException or StorageException or DataRootException or CryptographicException or OperationCanceledException)
        {
            _logger.RememberedLoginFailed("stored", ex);
        }
        finally
        {
            if (held)
            {
                _gate.Release();
            }

            SessionContext.Zero(current.Token);
            SessionContext.Zero(token);
            SessionContext.Zero(previous);
        }
    }

    public async Task<AuthenticatedUser?> ResumeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        byte[]? token = null;
        try
        {
            // Off the caller's (UI) thread: the file and DPAPI work below.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            var generation = Volatile.Read(ref _generation);
            try
            {
                token = await ReadTokenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StorageException or DataRootException)
            {
                // The disk cannot be read now: the user signs in by hand, the file stays for the next start.
                _logger.RememberedLoginFailed("read", ex);
                return null;
            }

            if (token is null)
            {
                return null;
            }

            var resumed = await _repository.ResumeRememberedLoginAsync(token, AuthService.MachineName, cancellationToken).ConfigureAwait(false);
            if (resumed is null)
            {
                _logger.RememberedLoginRejected();
                TryDeleteFile();
                return null;
            }

            if (generation != Volatile.Read(ref _generation))
            {
                // Signed out meanwhile: the new session is not used.
                await RevokeAsync(resumed.SessionToken).ConfigureAwait(false);
                return null;
            }

            var previous = _session.SignIn(resumed.User, resumed.SessionToken);
            _logger.LoginResumed(resumed.User.UserId, resumed.User.Role);
            if (previous is not null)
            {
                await RevokeAsync(previous).ConfigureAwait(false);
            }

            return resumed.User;
        }
        finally
        {
            _gate.Release();
            SessionContext.Zero(token);
        }
    }

    public async Task ForgetAsync(CancellationToken cancellationToken = default)
    {
        // Every keep or resume still running gives up what it makes (see RememberAsync).
        Interlocked.Increment(ref _generation);

        // The gate is wanted only to read the token for the server; the file goes in any case.
        var held = false;
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            held = true;
        }
        catch (OperationCanceledException)
        {
        }

        byte[]? token = null;
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                token = await ReadTokenAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StorageException or DataRootException or OperationCanceledException)
            {
                _logger.RememberedLoginFailed("read", ex);
            }

            // The file goes first: whatever happens on the server, this computer no longer opens the account.
            TryDeleteFile();
            if (token is not null)
            {
                _logger.RememberedLoginForgotten();
                await _repository.ForgetRememberedLoginAsync(token, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is DataAccessException or OperationCanceledException)
        {
            // A row left on the server cannot be used without the file, and ends after 90 days unused.
            _logger.RememberedLoginFailed("removed", ex);
        }
        finally
        {
            if (held)
            {
                _gate.Release();
            }

            SessionContext.Zero(token);
        }
    }

    /// <summary>No sign-out since <paramref name="generation"/>, and the session is still the one with <paramref name="token"/>.</summary>
    private bool IsStillCurrent(int generation, byte[] token)
    {
        if (generation != Volatile.Read(ref _generation))
        {
            return false;
        }

        var now = _session.CopyToken();
        try
        {
            return now is not null && CryptographicOperations.FixedTimeEquals(now, token);
        }
        finally
        {
            SessionContext.Zero(now);
        }
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>The kept token, or null when there is none or it cannot be used (then the file is removed).</summary>
    private async Task<byte[]?> ReadTokenAsync(CancellationToken cancellationToken)
    {
        byte[] blob;
        try
        {
            blob = await _files.ReadAsync(RelativePath, MaxFileBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.InnerException is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (StorageException ex) when (ex.InnerException is null)
        {
            // The store's own refusal of a file over the limit.
            _logger.RememberedLoginUnreadable("too large");
            TryDeleteFile();
            return null;
        }

        var plain = _protector.Unprotect(blob);
        if (plain is null || plain.Length != SqlAuthRepository.SessionTokenLength)
        {
            SessionContext.Zero(plain);
            _logger.RememberedLoginUnreadable(plain is null ? "not readable by this account" : "unexpected content");
            TryDeleteFile();
            return null;
        }

        return plain;
    }

    private async Task WriteTokenAsync(byte[] token)
    {
        var blob = _protector.Protect(token);
        DeleteFile();

        // Not cancellable: a half-done replacement would only lose the kept login.
        await _files.WriteNewAsync(RelativePath, blob, CancellationToken.None).ConfigureAwait(false);
    }

    private void DeleteFile() => _files.Delete(RelativePath);

    private void TryDeleteFile()
    {
        try
        {
            DeleteFile();
        }
        catch (Exception ex) when (ex is StorageException or DataRootException)
        {
            _logger.RememberedLoginFailed("removed", ex);
        }
    }

    private async Task RevokeAsync(byte[] token)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _auth.LogoutAsync(token, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DataAccessException or OperationCanceledException)
        {
            _logger.LogoutServerCallFailed(ex);
        }
        finally
        {
            SessionContext.Zero(token);
        }
    }
}
