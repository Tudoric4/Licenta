using System.Globalization;

namespace Licenta.Core.Ui;

/// <summary>
/// Localized interface texts. Implemented by the WPF application over its resource files;
/// view-models use it for texts they build themselves (messages with values in them).
/// </summary>
public interface ILocalizer
{
    AppLanguage Language { get; }

    /// <summary>Culture of <see cref="Language"/>, for formatting dates and numbers shown to the user.</summary>
    CultureInfo Culture { get; }

    /// <summary>The text for <paramref name="key"/> in the current language.</summary>
    string this[string key] { get; }

    /// <summary>The text for <paramref name="key"/> formatted with <paramref name="args"/> in <see cref="Culture"/>.</summary>
    string Format(string key, params object?[] args);

    /// <summary>Raised on the UI thread after the language changed.</summary>
    event EventHandler? LanguageChanged;
}

/// <summary>Applies language and theme to the running application. UI thread only.</summary>
public interface IAppearanceService
{
    /// <summary>What is applied now.</summary>
    UserPreferences Current { get; }

    /// <summary>The installation defaults from the configuration, used when nobody is signed in.</summary>
    UserPreferences Defaults { get; }

    void Apply(UserPreferences preferences);
}

/// <summary>Why the login screen is shown, when there is something to tell the user.</summary>
public enum LoginNotice
{
    None,

    /// <summary>The session expired or was ended by an administrator.</summary>
    SessionEnded,

    /// <summary>The first administrator was just created.</summary>
    AdministratorCreated,

    /// <summary>First-administrator creation was attempted but accounts already exist.</summary>
    AlreadyInitialized,
}

/// <summary>Switches between the top-level screens. UI thread only.</summary>
public interface IAppNavigator
{
    void ShowLogin(LoginNotice notice = LoginNotice.None);

    /// <summary>Opens the main window for the signed-in user.</summary>
    void ShowShell();
}

/// <summary>Questions put to the user from a view-model.</summary>
public interface IDialogService
{
    /// <summary>Returns true only when the user chose the confirm button. All texts are already localized.</summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText, CancellationToken cancellationToken = default);
}

/// <summary>The system dialogs for choosing what to import. UI thread only.</summary>
public interface IFilePicker
{
    /// <summary>The image files the user chose; empty when the dialog was cancelled.</summary>
    Task<IReadOnlyList<string>> PickImageFilesAsync(CancellationToken cancellationToken = default);

    /// <summary>The folder the user chose; null when the dialog was cancelled.</summary>
    Task<string?> PickFolderAsync(CancellationToken cancellationToken = default);
}

/// <summary>The system dialog for choosing where a file is saved. UI thread only.</summary>
public interface ISaveFilePicker
{
    /// <summary>The path of the CSV file the user chose to write; null when the dialog was cancelled.</summary>
    /// <param name="suggestedFileName">Offered in the dialog; the user may change it.</param>
    Task<string?> PickCsvSavePathAsync(string suggestedFileName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Lets work that the user watches without touching the keyboard or the mouse (an inspection)
/// count as activity: while a handle is held, the window does not lock itself after the idle
/// time. Implemented by the main window's view-model.
/// </summary>
public interface IUserActivity
{
    /// <summary>
    /// Until the returned object is disposed, the window is not locked for inactivity. Disposing
    /// it counts as activity (the idle time starts from then). Thread-safe; disposing twice
    /// counts once. Locking by the user's own request is not affected.
    /// </summary>
    IDisposable HoldActive();
}

/// <summary>
/// Lets a page ask for an immediate check of the session, after the server refused a call as
/// not authorized. When the session has ended, the user is taken back to the login screen.
/// </summary>
public interface ISessionGuard
{
    Task VerifySessionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// True while the window is locked, also while it waits for a fresh login after the session
    /// ended. Work that starts by itself (an automatic re-training) does not start then.
    /// </summary>
    bool IsLocked { get; }

    /// <summary>
    /// Until the returned object is disposed, the session is checked once a minute even while the
    /// window is locked, which keeps it from expiring as idle. For work that can take longer than a
    /// session may stay idle and whose result can only be recorded with a valid session (a
    /// training). The lock itself is not affected, and neither is the absolute lifetime of a
    /// session. When the session ends anyway while a handle is held (its absolute lifetime, or it
    /// was revoked), the window is locked instead of being left, so the work is not cancelled:
    /// unlocking is a fresh login.
    /// </summary>
    IDisposable KeepSessionAlive();

    /// <summary>
    /// For work that holds <see cref="KeepSessionAlive"/> and was refused as not authorized. Asks
    /// the server about the session now. Valid: returns false at once (the refusal is not about
    /// the session). Ended: the window is locked and the task completes with true once the user
    /// has unlocked it (a new session is in use), or with false when the window is left or
    /// <paramref name="cancellationToken"/> is cancelled. Never throws.
    /// </summary>
    Task<bool> RenewSessionAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Keeps the computer from going to sleep by itself while long work runs (a training). The
/// display may still turn off, and a sleep the user asks for (closing the lid, the power button)
/// is not prevented. Implemented by the WPF application; thread-safe.
/// </summary>
public interface ISystemAwake
{
    /// <summary>The computer stays awake until the returned object is disposed. Never throws.</summary>
    IDisposable KeepAwake();
}

/// <summary>
/// Lifetime of one top-level screen and everything created for it. Its token is cancelled when
/// the screen closes, which cancels the calls its view-models still have in flight.
/// </summary>
public sealed class ViewScope : IDisposable
{
    private readonly CancellationTokenSource _source = new();
    private int _disposed;

    public ViewScope()
    {
        // Captured once: CancellationTokenSource.Token throws after Dispose, the struct does not.
        Token = _source.Token;
    }

    public CancellationToken Token { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _source.Cancel();
        _source.Dispose();
    }
}

/// <summary>What a page may ask of the main window: open another page, or sign out.</summary>
public interface IShellCommands
{
    /// <summary>Opens <paramref name="page"/> if the user may open it now. Returns false otherwise.</summary>
    bool OpenPage(AppPage page);

    /// <summary>Ends the session, stops keeping it on this computer and returns to the login screen.</summary>
    Task SignOutAsync();
}
