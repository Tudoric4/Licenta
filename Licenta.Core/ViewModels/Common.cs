using CommunityToolkit.Mvvm.ComponentModel;
using Licenta.Core.Ui;

namespace Licenta.Core.ViewModels;

/// <summary>Which input a form wants focused after a failed submit.</summary>
public enum FormField
{
    None,
    Username,
    Password,
}

/// <summary>
/// An entry of a selection list: the value and its localized name. When the language changes
/// the name is updated in place; replacing the list would make the view drop its selection.
/// </summary>
public sealed partial class Choice<T> : ObservableObject
{
    public Choice(T value, string name)
    {
        Value = value;
        Name = name;
    }

    public T Value { get; }

    [ObservableProperty]
    public partial string Name { get; set; }

    /// <summary>The name: what assistive technology reads for an entry of a selection list.</summary>
    public override string ToString() => Name;
}

/// <summary>Texts shared by several view-models.</summary>
internal static class Messages
{
    /// <summary>"Too many attempts" with the waiting time when the server gave one.</summary>
    public static string Throttled(ILocalizer localizer, TimeSpan? retryAfter)
    {
        if (retryAfter is not { } wait || wait <= TimeSpan.Zero)
        {
            return localizer[TextKeys.ThrottledGeneric];
        }

        return wait.TotalSeconds < 60
            ? localizer.Format(TextKeys.ThrottledSeconds, (int)Math.Ceiling(wait.TotalSeconds))
            : localizer.Format(TextKeys.ThrottledMinutes, (int)Math.Ceiling(wait.TotalMinutes));
    }
}

/// <summary>
/// Base of the view-models shown inside the main window. Lives as long as the main window
/// (one instance per sign-in), so a page keeps its state while the user moves between pages.
/// </summary>
public abstract class PageViewModel : ObservableObject, IDisposable
{
    private bool _disposed;

    protected PageViewModel(ILocalizer localizer)
    {
        Localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        Localizer.LanguageChanged += HandleLanguageChanged;
    }

    public abstract AppPage Page { get; }

    protected ILocalizer Localizer { get; }

    /// <summary>Called by the view each time the page is shown.</summary>
    public virtual Task OnNavigatedToAsync() => Task.CompletedTask;

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Texts built in code are refreshed here; texts bound in XAML refresh by themselves.</summary>
    protected virtual void OnUiLanguageChanged()
    {
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (disposing)
        {
            Localizer.LanguageChanged -= HandleLanguageChanged;
        }
    }

    private void HandleLanguageChanged(object? sender, EventArgs e) => OnUiLanguageChanged();
}
