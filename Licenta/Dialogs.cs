using System.Windows;
using Licenta.Resources;

namespace Licenta;

/// <summary>Modal message boxes. Only localized resource keys are accepted, never exception text.</summary>
public static class Dialogs
{
    public static void ShowError(string messageKey, Window? owner = null)
    {
        Show(messageKey, MessageBoxImage.Error, owner);
    }

    public static void ShowInfo(string messageKey, Window? owner = null)
    {
        Show(messageKey, MessageBoxImage.Information, owner);
    }

    private static void Show(string messageKey, MessageBoxImage icon, Window? owner)
    {
        string message = Texts.Get(messageKey);
        string title = Texts.Get("App_Title");
        if (owner is { IsLoaded: true })
        {
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, icon);
        }
        else
        {
            MessageBox.Show(message, title, MessageBoxButton.OK, icon);
        }
    }
}
